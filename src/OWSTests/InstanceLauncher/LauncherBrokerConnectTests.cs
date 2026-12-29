using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using OWSData.Repositories.Implementations.InMemory;
using OWSInstanceLauncher.Services;
using OWSShared.Interfaces;
using OWSShared.Options;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;
using Xunit;
using FakeModel = OWSTests.InstanceLauncher.LauncherCommandDeliveryTests.FakeModel;

namespace OWSTests.InstanceLauncher
{
    /// <summary>
    /// Startup retries Instance Management and RabbitMQ until the launcher is consuming both command queues.
    /// TimedHostedService calls DoWork every 10 seconds, including after startup.
    /// </summary>
    public class LauncherBrokerConnectTests
    {
        private const int WorldServerId = 7;

        [Fact]
        public void DoWork_RecoversFromInstanceManagementAndBrokerFailures_BeforeHealthMonitoringChecksIn()
        {
            var broker = new FakeBroker { UnreachableAttempts = 2 };
            var launcherData = new OWSInstanceLauncherDataRepository();
            var instanceManagement = new InstanceManagementHttpClientFactory
            {
                RegisterResponses = new Queue<string>(new[] { null, "{\"success\":false}" }),
                StartResponses = new Queue<string>(new[] { null, "-1" })
            };
            ServerLauncherMQListener listener = Listener(broker, launcherData, instanceManagement);
            var healthMonitor = new ServerLauncherHealthMonitoring(
                Microsoft.Extensions.Options.Options.Create(new OWSInstanceLauncherOptions()), instanceManagement,
                new ZoneServerProcessesRepository(), launcherData);

            Assert.Empty(instanceManagement.Calls);
            for (int attempt = 0; attempt < 4; attempt++)
            {
                Assert.ThrowsAny<Exception>(listener.DoWork);
                healthMonitor.DoWork();
                Assert.Equal(0, broker.ConnectAttempts);
            }
            Assert.Equal(new[] { "RegisterLauncher", "RegisterLauncher", "RegisterLauncher", "StartInstanceLauncher", "StartInstanceLauncher" },
                instanceManagement.Calls);

            for (int attempt = 0; attempt < 2; attempt++)
            {
                Assert.Throws<BrokerUnreachableException>(listener.DoWork);
                healthMonitor.DoWork();
                Assert.Equal(0, launcherData.GetWorldServerID());
            }
            Assert.Empty(broker.Models);
            Assert.Equal(3, instanceManagement.Calls.Count(path => path == "StartInstanceLauncher"));
            Assert.Equal(6, instanceManagement.Calls.Count);

            listener.DoWork();
            listener.DoWork();
            healthMonitor.DoWork();

            Assert.Equal(3, broker.ConnectAttempts);
            string[] queues = { "ows.servershutdown.7.launcher", "ows.serverspinup.7.launcher" };
            Assert.Equal(queues, broker.Models.SelectMany(model => model.Queues).Select(queue => queue.Name).OrderBy(queue => queue));
            Assert.Equal(queues, broker.Models.SelectMany(model => model.Consumers).Select(consumer => consumer.Queue).OrderBy(queue => queue));
            Assert.Equal(WorldServerId, launcherData.GetWorldServerID());
            Assert.Equal(new[] { "GetZoneInstancesForWorldServer", "CleanUpInstances" }, instanceManagement.Calls.Skip(6));

            listener.Dispose();
            Assert.Equal("ShutDownInstanceLauncher", instanceManagement.Calls.Last());
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ConsumerLoss_PausesHeartbeatsUntilBothQueuesAreConsumingAgain(bool cancelSpinUp)
        {
            var broker = new FakeBroker();
            var launcherData = new OWSInstanceLauncherDataRepository();
            var instanceManagement = new InstanceManagementHttpClientFactory();
            var listener = Listener(broker, launcherData, instanceManagement);
            var healthMonitor = new ServerLauncherHealthMonitoring(
                Microsoft.Extensions.Options.Options.Create(new OWSInstanceLauncherOptions()), instanceManagement,
                new ZoneServerProcessesRepository(), launcherData);

            listener.DoWork();
            Assert.Equal(WorldServerId, launcherData.GetWorldServerID());
            var spinUp = Consumer(broker.Models[0]);
            var shutDown = Consumer(broker.Models[1]);
            if (cancelSpinUp)
            {
                await spinUp.HandleBasicCancel("ctag-1");
            }
            else
            {
                await shutDown.HandleModelShutdown(broker.Models[1].Model,
                    new ShutdownEventArgs(ShutdownInitiator.Peer, 406, "channel closed"));
            }

            Assert.Equal(0, launcherData.GetWorldServerID());
            healthMonitor.DoWork();
            Assert.Equal(new[] { "RegisterLauncher", "StartInstanceLauncher" }, instanceManagement.Calls);

            listener.DoWork();
            // A late notification from the old connection must not take down the replacement.
            await shutDown.HandleBasicCancel("ctag-1");
            listener.DoWork();
            Assert.Equal(1, broker.Aborts);
            Assert.Equal(2, broker.ConnectAttempts);
            Assert.Equal(new[] { "ows.serverspinup.7.launcher", "ows.servershutdown.7.launcher" },
                broker.Models.Skip(2).SelectMany(model => model.Consumers).Select(consumer => consumer.Queue));
            Assert.Equal(WorldServerId, launcherData.GetWorldServerID());
            healthMonitor.DoWork();
            Assert.Equal(new[] { "GetZoneInstancesForWorldServer", "CleanUpInstances" }, instanceManagement.Calls.Skip(2));
        }

        [Fact]
        public async Task ConnectionDrop_PausesHeartbeats_AndLeavesBothConsumersToRabbitMQRecovery()
        {
            var broker = new FakeBroker();
            var launcherData = new OWSInstanceLauncherDataRepository();
            var instanceManagement = new InstanceManagementHttpClientFactory();
            var listener = Listener(broker, launcherData, instanceManagement);
            var healthMonitor = new ServerLauncherHealthMonitoring(
                Microsoft.Extensions.Options.Options.Create(new OWSInstanceLauncherOptions()), instanceManagement,
                new ZoneServerProcessesRepository(), launcherData);
            listener.DoWork();

            broker.IsOpen = false;
            var reason = new ShutdownEventArgs(ShutdownInitiator.Library, 541, "connection lost");
            foreach (var model in broker.Models)
            {
                await Consumer(model).HandleModelShutdown(model.Model, reason);
            }
            listener.DoWork();
            healthMonitor.DoWork();
            Assert.Equal(0, launcherData.GetWorldServerID());
            // The zone instance list request is what stamps the launcher's heartbeat.
            Assert.Equal(new[] { "RegisterLauncher", "StartInstanceLauncher" }, instanceManagement.Calls);

            broker.IsOpen = true;
            listener.DoWork();
            healthMonitor.DoWork();
            Assert.Equal(WorldServerId, launcherData.GetWorldServerID());
            Assert.Equal(new[] { "GetZoneInstancesForWorldServer", "CleanUpInstances" }, instanceManagement.Calls.Skip(2));

            Assert.Equal(0, broker.Aborts);
            Assert.Equal(1, broker.ConnectAttempts);
            Assert.Equal(2, broker.Models.SelectMany(model => model.Consumers).Count());

            // A tick that arrives after shutdown must not resume heartbeats on the still-open connection.
            listener.Dispose();
            listener.DoWork();
            Assert.Equal(0, launcherData.GetWorldServerID());
        }

        private static IAsyncBasicConsumer Consumer(FakeModel model) =>
            Assert.IsAssignableFrom<IAsyncBasicConsumer>(Assert.Single(model.Consumers).Consumer);

        [Fact]
        public void DoWork_ActivatesEvenWithACachedWorldServerId()
        {
            var broker = new FakeBroker();
            var launcherData = new OWSInstanceLauncherDataRepository();
            launcherData.SetWorldServerID(42);
            var instanceManagement = new InstanceManagementHttpClientFactory();
            ServerLauncherMQListener listener = Listener(broker, launcherData, instanceManagement);

            Assert.Equal(0, launcherData.GetWorldServerID());
            listener.DoWork();

            Assert.Equal(new[] { "RegisterLauncher", "StartInstanceLauncher" }, instanceManagement.Calls);
            Assert.Equal(WorldServerId, launcherData.GetWorldServerID());
        }

        [Fact]
        public void DoWork_RetriesUntilRabbitMQIsReachable_ThenConsumesBothQueues()
        {
            var broker = new FakeBroker { UnreachableAttempts = 1 };
            ServerLauncherMQListener listener = Listener(broker);

            //Building the listener does not depend on the broker.
            Assert.Equal(0, broker.ConnectAttempts);

            //The broker is down: the call throws, which keeps TimedHostedService retrying.
            Assert.ThrowsAny<Exception>(listener.DoWork);
            Assert.Empty(broker.Models);

            //The broker is back.
            listener.DoWork();

            Assert.Equal(2, broker.ConnectAttempts);
            Assert.Equal(new[] { "ows.servershutdown.7.launcher", "ows.serverspinup.7.launcher" },
                broker.Models.SelectMany(model => model.Consumers).Select(consumer => consumer.Queue).OrderBy(queue => queue));
            Assert.All(broker.Models.SelectMany(model => model.Consumers), consumer => Assert.False(consumer.AutoAck));

            //A later call, should one still run, neither reconnects nor adds consumers.
            listener.DoWork();

            Assert.Equal(2, broker.ConnectAttempts);
            Assert.Equal(2, broker.Models.SelectMany(model => model.Consumers).Count());
        }

        [Fact]
        public void DoWork_ThatFailsHalfwayThrough_AbortsTheConnection_SoTheRetryDoesNotDoubleTheConsumers()
        {
            //Connects, then the broker goes away before the shut-down channel is open.
            var broker = new FakeBroker { FailCreateModelNumber = 2 };
            ServerLauncherMQListener listener = Listener(broker);

            Assert.ThrowsAny<Exception>(listener.DoWork);
            Assert.Equal(1, broker.Aborts);

            listener.DoWork();

            Assert.Equal(2, broker.ConnectAttempts);
            Assert.Equal(1, broker.Aborts);
            //Only the channels of the second connection have consumers: one per queue.
            List<FakeModel> secondConnection = broker.Models.Skip(1).ToList();
            Assert.Equal(new[] { "ows.servershutdown.7.launcher", "ows.serverspinup.7.launcher" },
                secondConnection.SelectMany(model => model.Consumers).Select(consumer => consumer.Queue).OrderBy(queue => queue));
            Assert.Empty(broker.Models[0].Consumers);
        }

        private static ServerLauncherMQListener Listener(FakeBroker broker, OWSInstanceLauncherDataRepository launcherData = null,
            InstanceManagementHttpClientFactory instanceManagement = null)
        {
            var options = new OWSInstanceLauncherOptions
            {
                OWSAPIKey = Guid.NewGuid().ToString(),
                LauncherGuid = Guid.NewGuid().ToString(),
                MaxNumberOfInstances = 10
            };

            return new ServerLauncherMQListener(new FixedWritableOptions(options), Microsoft.Extensions.Options.Options.Create(new APIPathOptions()),
                instanceManagement ?? new InstanceManagementHttpClientFactory(), new ZoneServerProcessesRepository(),
                launcherData ?? new OWSInstanceLauncherDataRepository(), broker.Factory);
        }

        /// <summary>An IConnectionFactory whose connections hand out FakeModels; it can refuse connections or fail a channel.</summary>
        internal sealed class FakeBroker
        {
            public int UnreachableAttempts { get; set; }
            public int FailCreateModelNumber { get; set; }
            public int ConnectAttempts { get; private set; }
            public int Aborts { get; private set; }
            public bool IsOpen { get; set; } = true;
            public List<FakeModel> Models { get; } = new();

            private int _createModelCalls;

            public IConnectionFactory Factory => OWSTests.PublicAPI.GetServerToConnectToRequestTests.Stub<IConnectionFactory>.Create(new()
            {
                [nameof(IConnectionFactory.CreateConnection)] = _ => Connect()
            });

            private IConnection Connect()
            {
                ConnectAttempts++;
                if (ConnectAttempts <= UnreachableAttempts)
                {
                    throw new BrokerUnreachableException(new InvalidOperationException("connection refused"));
                }

                return OWSTests.PublicAPI.GetServerToConnectToRequestTests.Stub<IConnection>.Create(new()
                {
                    [nameof(IConnection.CreateModel)] = _ => CreateModel(),
                    ["get_" + nameof(IConnection.IsOpen)] = _ => IsOpen,
                    ["add_" + nameof(IConnection.ConnectionShutdown)] = _ => null,
                    [nameof(IConnection.Abort)] = _ => { Aborts++; return null; },
                    [nameof(IConnection.Close)] = _ => null
                });
            }

            private IModel CreateModel()
            {
                if (++_createModelCalls == FailCreateModelNumber)
                {
                    throw new InvalidOperationException("connection lost");
                }

                FakeModel model = FakeModel.Create();
                Models.Add(model);
                return model.Model;
            }
        }

        internal sealed class FixedWritableOptions : IWritableOptions<OWSInstanceLauncherOptions>
        {
            public FixedWritableOptions(OWSInstanceLauncherOptions value)
            {
                Value = value;
            }

            public OWSInstanceLauncherOptions Value { get; }

            public void Update(Action<OWSInstanceLauncherOptions> applyChanges) => applyChanges(Value);
        }

        private sealed class InstanceManagementHttpClientFactory : HttpMessageHandler, IHttpClientFactory
        {
            public List<string> Calls { get; } = new();
            public Queue<string> RegisterResponses { get; init; } = new();
            public Queue<string> StartResponses { get; init; } = new();

            public HttpClient CreateClient(string name) =>
                new HttpClient(this, disposeHandler: false) { BaseAddress = new Uri("http://localhost/") };

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                string endpoint = request.RequestUri.Segments.Last();
                Calls.Add(endpoint);
                string body = endpoint switch
                {
                    "RegisterLauncher" when RegisterResponses.TryDequeue(out string response) => response,
                    "StartInstanceLauncher" when StartResponses.TryDequeue(out string response) => response,
                    "StartInstanceLauncher" => WorldServerId.ToString(),
                    "GetZoneInstancesForWorldServer" => "[]",
                    _ => "{\"success\":true}"
                };
                if (body == null)
                {
                    throw new HttpRequestException("Instance Management response was lost.");
                }

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
            }
        }
    }
}
