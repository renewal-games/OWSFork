using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using OWSCharacterPersistence.Controllers;
using OWSData.Models.Composites;
using OWSData.Repositories.Interfaces;
using OWSShared;
using OWSShared.Implementations;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using Xunit;

namespace OWSTests.CharacterPersistence
{
    /// <summary>
    /// A gift is taken at most once, so ZoneSync takes the commands only after everything else in the reply is ready.
    /// </summary>
    public class ZoneSyncTests
    {
        private const int ZoneInstanceId = 7;

        private static async Task<ZoneSyncController.ZoneSyncResponse> Sync(IZoneOpsRepository zoneOps, IConsoleSettingsRepository settings, params string[] events)
        {
            var http = new DefaultHttpContext();
            http.Request.Headers[SamsaraServiceKeyCheck.Header] = TestServiceKey.Key;
            var controller = new ZoneSyncController(zoneOps, settings, new HeaderCustomerGUID())
            {
                ControllerContext = new ControllerContext { HttpContext = http }
            };

            IActionResult result = await controller.Sync(new ZoneSyncController.ZoneSyncRequest
            {
                ZoneInstanceId = ZoneInstanceId,
                Events = events.Select(json => JsonSerializer.Deserialize<JsonElement>(json)).ToList()
            });
            return Assert.IsType<ZoneSyncController.ZoneSyncResponse>(Assert.IsType<OkObjectResult>(result).Value);
        }

        [Theory]
        [InlineData("give_item")]
        [InlineData("give_juri")]
        public async Task FailedSettingsRead_LeavesTheGiftForTheNextSync(string gift)
        {
            IZoneOpsRepository zoneOps = FakeZoneOps.Create(gift, out FakeZoneOps fake);
            var settings = new FakeSettings { Fail = true };

            await Assert.ThrowsAsync<TimeoutException>(() => Sync(zoneOps, settings));
            Assert.Equal(0, fake.Takes);

            settings.Fail = false;
            ZoneSyncController.ZoneSyncResponse reply = await Sync(zoneOps, settings);

            Assert.Equal(gift, Assert.Single(reply.Commands).Command);
            Assert.Equal("Hello", reply.Motd);
            Assert.Equal(2, reply.Rates.Exp);
            Assert.Equal("Closing soon", reply.Maintenance.Message);
        }

        private const string GoodEvent = @"{""id"":""7f2b6c3e-5a1d-4c8e-9f00-112233445566"",""event"":""level_up"",""ts"":""2026-10-22T10:00:00Z""}";

        [Theory]
        [InlineData(@"{""id"":42,""event"":""level_up"",""ts"":""2026-10-22T10:00:00Z""}")]
        [InlineData(@"{""id"":""7f2b6c3e-5a1d-4c8e-9f00-112233445567"",""event"":""level_\ud83d"",""ts"":""2026-10-22T10:00:00Z""}")]
        public async Task UnreadableEvent_StillDeliversCommandsAndStoresTheOtherEvents(string unreadable)
        {
            IZoneOpsRepository zoneOps = FakeZoneOps.Create("kick", out FakeZoneOps fake);

            ZoneSyncController.ZoneSyncResponse reply = await Sync(zoneOps, new FakeSettings(), unreadable, GoodEvent);

            Assert.Equal("kick", Assert.Single(reply.Commands).Command);
            Assert.Equal("level_up", Assert.Single(fake.StoredEvents).Event);
        }

        // The zone forgets its events once a sync succeeds, so one that could not store them has to fail.
        [Fact]
        public async Task FailedEventStore_FailsTheSyncAndLeavesTheCommand()
        {
            IZoneOpsRepository zoneOps = FakeZoneOps.Create("kick", out FakeZoneOps fake);
            fake.FailEvents = true;

            await Assert.ThrowsAsync<TimeoutException>(() => Sync(zoneOps, new FakeSettings(), GoodEvent));
            Assert.Equal(0, fake.Takes);
        }

        private sealed class FakeSettings : IConsoleSettingsRepository
        {
            public bool Fail { get; set; }

            public Task<IReadOnlyDictionary<string, string>> GetAll()
            {
                if (Fail) return Task.FromException<IReadOnlyDictionary<string, string>>(new TimeoutException("settings read"));

                DateTime now = DateTime.UtcNow;
                return Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>
                {
                    [ConsoleSettingKeys.Motd] = "Hello",
                    [ConsoleSettingKeys.RateEvent] = ConsoleSettingValues.Write(new RateEvent
                    {
                        Name = "Harvest", Exp = 2, Drop = 1, StartsAt = now.AddHours(-1), EndsAt = now.AddHours(1)
                    }),
                    [ConsoleSettingKeys.Maintenance] = ConsoleSettingValues.Write(new MaintenanceWindow
                    {
                        StartsAt = now.AddHours(1), Message = "Closing soon"
                    })
                });
            }

            public Task<IEnumerable<ConsoleSetting>> GetAllRows() => throw new NotSupportedException();

            public Task Set(string key, string value, string updatedBy) => throw new NotSupportedException();
        }

        /// <summary>Holds one pending command and, like the real repository, hands it out once.</summary>
        public class FakeZoneOps : DispatchProxy
        {
            private readonly List<ZoneCommand> _pending = new();

            public int Takes { get; private set; }

            public bool FailEvents { get; set; }

            public List<GameEventIn> StoredEvents { get; } = new();

            public static IZoneOpsRepository Create(string command, out FakeZoneOps fake)
            {
                IZoneOpsRepository repository = Create<IZoneOpsRepository, FakeZoneOps>();
                fake = (FakeZoneOps)(object)repository;
                fake._pending.Add(new ZoneCommand { CommandID = 1, Command = command, CharacterName = "Receiver", Args = "{}", DeliveryAttempt = 1 });
                return repository;
            }

            protected override object Invoke(MethodInfo targetMethod, object[] args)
            {
                switch (targetMethod.Name)
                {
                    case nameof(IZoneOpsRepository.AddEvents):
                        if (FailEvents) return Task.FromException<int>(new TimeoutException("event store"));
                        var events = (IReadOnlyCollection<GameEventIn>)args[2];
                        StoredEvents.AddRange(events);
                        return Task.FromResult(events.Count);
                    case nameof(IZoneOpsRepository.CompleteCommands):
                        return Task.CompletedTask;
                    case nameof(IZoneOpsRepository.TakePendingCommands):
                        Takes++;
                        List<ZoneCommand> taken = _pending.ToList();
                        _pending.Clear();
                        return Task.FromResult<IEnumerable<ZoneCommand>>(taken);
                    default:
                        throw new NotSupportedException(targetMethod.Name);
                }
            }
        }
    }
}
