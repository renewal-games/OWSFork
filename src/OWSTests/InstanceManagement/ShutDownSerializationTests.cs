using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using OWSData.Models.Composites;
using OWSData.Models.StoredProcs;
using OWSData.Repositories.Interfaces;
using OWSInstanceManagement.Requests.Instance;
using OWSShared.Implementations;
using OWSShared.Messages;
using OWSShared.Options;
using Xunit;
using static OWSTests.InstanceManagement.ZoneInstanceLookupFailureTests;

namespace OWSTests.InstanceManagement
{
    /// <summary>
    /// #246: ShutDownServerInstance restores the status it read when its own publish certainly queued nothing. That is only
    /// safe while no other shutdown of the instance can run in between, so the per-instance shutdown lock must be held from
    /// before the status read until after the rollback. The races themselves run against Postgres in InstanceShutdownTests.
    /// </summary>
    public class ShutDownSerializationTests
    {
        private const int ReadyStatus = 2;
        private const int ZoneInstanceID = 5;

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ShutDown_HoldsTheInstanceLock_FromTheStatusReadUntilAfterAnyRollback(bool publishFails)
        {
            var calls = new List<string>();
            var request = new PublishingShutDownRequest(calls) { WorldServerID = 7, ZoneInstanceID = ZoneInstanceID, PublishFails = publishFails };

            SuccessAndErrorMessage result = await Handle(request, Repository(calls));

            Assert.Equal(!publishFails, result.Success);
            string[] expected = publishFails
                ? new[] { "lock", nameof(IInstanceManagementRepository.GetZoneInstance), nameof(IInstanceManagementRepository.BeginZoneInstanceShutdown), "publish", nameof(IInstanceManagementRepository.SetZoneInstanceStatus) + ":2", "unlock" }
                : new[] { "lock", nameof(IInstanceManagementRepository.GetZoneInstance), nameof(IInstanceManagementRepository.BeginZoneInstanceShutdown), "publish", "unlock" };
            Assert.Equal(expected, calls);
        }

        //No lock, no shutdown: the request fails before reading or changing the row, so nothing is published or rolled back.
        [Fact]
        public async Task ShutDown_WhoseLockCannotBeTaken_ChangesNothing()
        {
            var calls = new List<string>();
            IInstanceManagementRepository repository = Repository(calls, lockFails: true);
            var request = new PublishingShutDownRequest(calls) { WorldServerID = 7, ZoneInstanceID = ZoneInstanceID };
            request.SetData(Microsoft.Extensions.Options.Options.Create(new RabbitMQOptions()), repository, new HeaderCustomerGUID { CustomerGUID = Guid.NewGuid() });

            await Assert.ThrowsAsync<TimeoutException>(() => request.Handle());

            Assert.Equal(new[] { "lock" }, calls);
        }

        private static IInstanceManagementRepository Repository(List<string> calls, bool lockFails = false) =>
            Stub<IInstanceManagementRepository>.Create(new()
            {
                [nameof(IInstanceManagementRepository.AcquireZoneInstanceShutdownLock)] = _ =>
                {
                    calls.Add("lock");
                    return lockFails
                        ? Task.FromException<IAsyncDisposable>(new TimeoutException("lock wait timed out"))
                        : Task.FromResult<IAsyncDisposable>(new RecordingLock(calls));
                },
                [nameof(IInstanceManagementRepository.GetZoneInstance)] = _ =>
                {
                    calls.Add(nameof(IInstanceManagementRepository.GetZoneInstance));
                    return Task.FromResult(new GetServerInstanceFromPort { MapInstanceID = ZoneInstanceID, WorldServerID = 7, Status = ReadyStatus });
                },
                [nameof(IInstanceManagementRepository.BeginZoneInstanceShutdown)] = _ =>
                {
                    calls.Add(nameof(IInstanceManagementRepository.BeginZoneInstanceShutdown));
                    return Task.FromResult(new SuccessAndErrorMessage { Success = true, ErrorMessage = "" });
                },
                [nameof(IInstanceManagementRepository.SetZoneInstanceStatus)] = args =>
                {
                    calls.Add($"{nameof(IInstanceManagementRepository.SetZoneInstanceStatus)}:{args[2]}");
                    return Task.FromResult(new SuccessAndErrorMessage { Success = true, ErrorMessage = "" });
                }
            });

        private static async Task<SuccessAndErrorMessage> Handle(ShutDownServerInstanceRequest request, IInstanceManagementRepository repository)
        {
            request.SetData(Microsoft.Extensions.Options.Options.Create(new RabbitMQOptions()), repository, new HeaderCustomerGUID { CustomerGUID = Guid.NewGuid() });

            IActionResult result = await request.Handle();

            return Assert.IsType<SuccessAndErrorMessage>(Assert.IsType<OkObjectResult>(result).Value);
        }

        private sealed class RecordingLock : IAsyncDisposable
        {
            private readonly List<string> _calls;

            public RecordingLock(List<string> calls)
            {
                _calls = calls;
            }

            public ValueTask DisposeAsync()
            {
                _calls.Add("unlock");
                return ValueTask.CompletedTask;
            }
        }

        private sealed class PublishingShutDownRequest : ShutDownServerInstanceRequest
        {
            private readonly List<string> _calls;

            public PublishingShutDownRequest(List<string> calls)
            {
                _calls = calls;
            }

            public bool PublishFails { get; set; }

            protected override void PublishShutDownMessage(int worldServerID)
            {
                _calls.Add("publish");

                if (PublishFails)
                {
                    throw new LauncherCommandNotDeliveredException("RabbitMQ is unreachable.", new InvalidOperationException("connection refused"), certainlyNotQueued: true);
                }
            }
        }
    }
}
