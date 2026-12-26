using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using OWSData.Models.Composites;
using OWSData.Models.StoredProcs;
using OWSData.Repositories.Implementations.InMemory;
using OWSData.Repositories.Interfaces;
using OWSInstanceLauncher.Services;
using OWSInstanceManagement.Requests.Instance;
using OWSShared.Interfaces;
using OWSShared.Messages;
using OWSShared.Options;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Xunit;

namespace OWSTests.InstanceLauncher
{
    /// <summary>
    /// Spin-up and shut-down commands must not be lost between Instance Management and the launcher: the publisher only
    /// reports success once RabbitMQ confirmed the command reached a launcher queue, and the launcher only acks a command
    /// after handling it, so one it dies on is delivered again, without starting a second server.
    /// </summary>
    public class LauncherCommandDeliveryTests
    {
        private static readonly byte[] Body = { 1, 2, 3 };
        private static readonly Guid LauncherCustomerGuid = Guid.NewGuid();

        [Fact]
        public void Publish_IsPersistentMandatoryAndConfirmed()
        {
            FakeModel model = FakeModel.Create();

            LauncherCommandChannel.Publish(model.Model, LauncherCommandChannel.SpinUpExchange, 7, Body);

            Assert.True(model.ConfirmSelected);
            FakeModel.Published published = Assert.Single(model.Publishes);
            Assert.Equal("ows.serverspinup", published.Exchange);
            Assert.Equal("ows.serverspinup.7", published.RoutingKey);
            Assert.True(published.Mandatory);
            Assert.True(published.Properties.Persistent);
            Assert.True(model.WaitedForConfirms);
            Assert.Empty(model.ReturnHandlers);
        }

        [Fact]
        public void Publish_ThrowsWhenNoLauncherQueueIsBound()
        {
            FakeModel model = FakeModel.Create();
            model.ReturnUnroutable = true;

            var ex = Assert.Throws<LauncherCommandNotDeliveredException>(
                () => LauncherCommandChannel.Publish(model.Model, LauncherCommandChannel.ShutDownExchange, 7, Body));

            Assert.Contains("World Server 7", ex.Message);
            Assert.True(ex.CertainlyNotQueued);
            Assert.Empty(model.ReturnHandlers);
        }

        [Fact]
        public void Publish_ThrowsWhenTheBrokerDoesNotConfirm()
        {
            FakeModel model = FakeModel.Create();
            model.ConfirmFailure = new TimeoutException("no confirm");

            var ex = Assert.Throws<LauncherCommandNotDeliveredException>(
                () => LauncherCommandChannel.Publish(model.Model, LauncherCommandChannel.SpinUpExchange, 7, Body));

            // The command went out before the confirm was lost, so the broker may have queued it for a launcher.
            Assert.Single(model.Publishes);
            Assert.False(ex.CertainlyNotQueued);
            Assert.False(LauncherCommandChannel.CertainlyNotQueued(ex));
        }

        [Fact]
        public void Publish_FailingBeforeAnythingIsSent_IsCertainlyNotQueued()
        {
            FakeModel model = FakeModel.Create();
            model.ConfirmSelectFailure = new InvalidOperationException("channel closed");

            var ex = Assert.Throws<LauncherCommandNotDeliveredException>(
                () => LauncherCommandChannel.Publish(model.Model, LauncherCommandChannel.SpinUpExchange, 7, Body));

            Assert.Empty(model.Publishes);
            Assert.True(ex.CertainlyNotQueued);
        }

        [Fact]
        public void ConnectAndPublish_UnreachableBroker_IsCertainlyNotQueued()
        {
            IConnectionFactory factory = OWSTests.PublicAPI.GetServerToConnectToRequestTests.Stub<IConnectionFactory>.Create(new()
            {
                [nameof(IConnectionFactory.CreateConnection)] = _ => throw new InvalidOperationException("connection refused")
            });

            var ex = Assert.Throws<LauncherCommandNotDeliveredException>(
                () => LauncherCommandChannel.ConnectAndPublish(factory, LauncherCommandChannel.SpinUpExchange, 7, Body));

            Assert.True(ex.CertainlyNotQueued);
        }

        [Fact]
        public void ConnectAndPublish_LostConfirm_IsNotCertain()
        {
            FakeModel model = FakeModel.Create();
            // The connection drops while waiting for the confirm.
            model.ConfirmFailure = new System.IO.IOException("connection lost");
            IConnection connection = OWSTests.PublicAPI.GetServerToConnectToRequestTests.Stub<IConnection>.Create(new()
            {
                [nameof(IConnection.CreateModel)] = _ => model.Model,
                [nameof(IDisposable.Dispose)] = _ => null
            });
            IConnectionFactory factory = OWSTests.PublicAPI.GetServerToConnectToRequestTests.Stub<IConnectionFactory>.Create(new()
            {
                [nameof(IConnectionFactory.CreateConnection)] = _ => connection
            });

            var ex = Assert.Throws<LauncherCommandNotDeliveredException>(
                () => LauncherCommandChannel.ConnectAndPublish(factory, LauncherCommandChannel.SpinUpExchange, 7, Body));

            Assert.Single(model.Publishes);
            Assert.False(ex.CertainlyNotQueued);
        }


        [Fact]
        public void DeclareLauncherQueue_IsDurableSharedAndBound()
        {
            FakeModel model = FakeModel.Create();

            string queue = LauncherCommandChannel.DeclareLauncherQueue(model.Model, LauncherCommandChannel.SpinUpExchange, 7);

            Assert.Equal("ows.serverspinup.7.launcher", queue);
            FakeModel.DeclaredQueue declared = Assert.Single(model.Queues);
            Assert.True(declared.Durable);
            Assert.False(declared.Exclusive);
            Assert.False(declared.AutoDelete);
            Assert.Equal(("ows.serverspinup.7.launcher", "ows.serverspinup", "ows.serverspinup.7"), Assert.Single(model.Bindings));
        }

        [Fact]
        public async Task SpinUpServerInstance_ReportsServiceUnavailableWhenNoLauncherCanReceiveIt()
        {
            var request = new RecordingSpinUpRequest { WorldServerID = 7, ZoneInstanceID = 42, ZoneName = "Map", Port = 7777,
                PublishFailure = new LauncherCommandNotDeliveredException("No launcher is listening for World Server 7.", certainlyNotQueued: true) };
            request.SetData(Microsoft.Extensions.Options.Options.Create(new RabbitMQOptions()), FakeInstanceManagementRepository.Returning(MatchingRow()), new FixedCustomerGuid());

            var result = Assert.IsType<ObjectResult>(await request.Handle());
            Assert.Equal(StatusCodes.Status503ServiceUnavailable, result.StatusCode);

            var output = Assert.IsType<SuccessAndErrorMessage>(result.Value);
            Assert.False(output.Success);
            Assert.Contains("42", output.ErrorMessage);
        }

        [Fact]
        public async Task SpinUpServerInstance_ReportsGatewayTimeoutWhenTheCommandMayBeQueued()
        {
            // The broker may have queued the command before its confirm was lost: the caller must not discard the instance.
            var request = new RecordingSpinUpRequest { WorldServerID = 7, ZoneInstanceID = 42, ZoneName = "Map", Port = 7777,
                PublishFailure = new LauncherCommandNotDeliveredException("RabbitMQ did not confirm.", new TimeoutException()) };
            request.SetData(Microsoft.Extensions.Options.Options.Create(new RabbitMQOptions()), FakeInstanceManagementRepository.Returning(MatchingRow()), new FixedCustomerGuid());

            var result = Assert.IsType<ObjectResult>(await request.Handle());
            Assert.Equal(StatusCodes.Status504GatewayTimeout, result.StatusCode);
            Assert.False(Assert.IsType<SuccessAndErrorMessage>(result.Value).Success);
        }

        [Fact]
        public async Task SpinUpServerInstance_ReportsSuccessOnceConfirmed()
        {
            var request = new RecordingSpinUpRequest { WorldServerID = 7, ZoneInstanceID = 42, ZoneName = "Map", Port = 7777 };
            request.SetData(Microsoft.Extensions.Options.Options.Create(new RabbitMQOptions()), FakeInstanceManagementRepository.Returning(MatchingRow()), new FixedCustomerGuid());

            var result = Assert.IsType<OkObjectResult>(await request.Handle());

            Assert.True(Assert.IsType<SuccessAndErrorMessage>(result.Value).Success);
            MQSpinUpServerMessage published = Assert.Single(request.Published);
            Assert.Equal(42, published.ZoneInstanceID);
            Assert.Equal(7, published.WorldServerID);
        }

        [Theory]
        [InlineData(7, 42, -1)]
        [InlineData(7, 42, 0)]
        [InlineData(7, 42, 65536)]
        [InlineData(0, 42, 7777)]
        [InlineData(-7, 42, 7777)]
        [InlineData(7, 0, 7777)]
        [InlineData(7, -42, 7777)]
        public async Task SpinUpServerInstance_RejectsOutOfRangeValues_WithoutPublishing(int worldServerId, int zoneInstanceId, int port)
        {
            var request = new RecordingSpinUpRequest { WorldServerID = worldServerId, ZoneInstanceID = zoneInstanceId, ZoneName = "Map", Port = port };
            request.SetData(Microsoft.Extensions.Options.Options.Create(new RabbitMQOptions()), FakeInstanceManagementRepository.Returning(MatchingRow()), new FixedCustomerGuid());

            Assert.IsType<BadRequestObjectResult>(await request.Handle());

            Assert.Empty(request.Published);
        }

        [Theory]
        [InlineData(8, 42, "Map", 7777)] //Another launcher's row.
        [InlineData(7, 42, "Map", 7778)] //Another port than the row was given.
        [InlineData(7, 42, "OtherMap", 7777)] //Another map than the row is for.
        [InlineData(7, 43, "Map", 7777)] //No such row, or another customer's: the lookup comes back empty.
        public async Task SpinUpServerInstance_RejectsValuesThatDoNotMatchTheRow_WithoutPublishing(int worldServerId, int zoneInstanceId, string zoneName, int port)
        {
            var request = new RecordingSpinUpRequest { WorldServerID = worldServerId, ZoneInstanceID = zoneInstanceId, ZoneName = zoneName, Port = port };
            request.SetData(Microsoft.Extensions.Options.Options.Create(new RabbitMQOptions()), FakeInstanceManagementRepository.Returning(MatchingRow()), new FixedCustomerGuid());

            Assert.IsType<BadRequestObjectResult>(await request.Handle());

            Assert.Empty(request.Published);
        }

        [Fact]
        public async Task ProcessDelivery_AcksOnlyAfterTheHandlerFinishes()
        {
            FakeModel model = FakeModel.Create();
            var handlerDone = new TaskCompletionSource();

            Task processing = ServerLauncherMQListener.ProcessDelivery(model.Model, Delivery(5, redelivered: false), "spin-up", () => handlerDone.Task);

            //A launcher that dies here never acked, so the broker keeps the command for the next consumer.
            Assert.Empty(model.Acks);

            handlerDone.SetResult();
            await processing;

            Assert.Equal(new ulong[] { 5 }, model.Acks);
            Assert.Empty(model.Nacks);
        }

        [Fact]
        public async Task ProcessDelivery_RequeuesOnceThenDrops()
        {
            FakeModel model = FakeModel.Create();
            Func<Task> failing = () => throw new InvalidOperationException("boom");

            await ServerLauncherMQListener.ProcessDelivery(model.Model, Delivery(5, redelivered: false), "spin-up", failing);
            await ServerLauncherMQListener.ProcessDelivery(model.Model, Delivery(6, redelivered: true), "spin-up", failing);

            Assert.Empty(model.Acks);
            Assert.Equal(new[] { (5UL, true), (6UL, false) }, model.Nacks);
        }

        [Theory]
        [InlineData("503")]
        [InlineData("500")]
        [InlineData("429")]
        [InlineData("408")]
        [InlineData("no response")]
        [InlineData("timeout")]
        public async Task SpinUp_WhoseLookupInstanceManagementCannotAnswer_IsRequeuedAfterADelayUntilItCan(string failure)
        {
            var instanceManagement = new FakeInstanceManagement { LookupFailure = failure };
            var delays = new List<TimeSpan>();
            StartedListener(instanceManagement, out FakeModel model, (delay, _) =>
            {
                delays.Add(delay);
                return Task.CompletedTask;
            });

            await DeliverSpinUp(model, 1, redelivered: false);
            await DeliverSpinUp(model, 2, redelivered: true);
            await DeliverSpinUp(model, 3, redelivered: true);

            Assert.Empty(model.Acks);
            Assert.Equal(new[] { (1UL, true), (2UL, true), (3UL, true) }, model.Nacks);
            Assert.Equal(Enumerable.Repeat(ServerLauncherMQListener.SpinUpLookupRetryDelay, 3), delays);

            //Instance Management is back: the lookup passes and the command is handled, which here ends at the instance limit of 0.
            instanceManagement.LookupFailure = null;
            await DeliverSpinUp(model, 4, redelivered: true);

            Assert.Equal(new ulong[] { 4 }, model.Acks);
            Assert.Equal(3, model.Nacks.Count);
            Assert.Contains("CompleteZoneInstanceShutdown", instanceManagement.Calls);
        }

        [Fact]
        public async Task SpinUp_KeptThroughAnOutage_IsFinishedWithoutAServer_WhenItsRowIsGoneAfterwards()
        {
            var instanceManagement = new FakeInstanceManagement { LookupFailure = "503" };
            StartedListener(instanceManagement, out FakeModel model, (_, _) => Task.CompletedTask);

            await DeliverSpinUp(model, 1, redelivered: false);
            await DeliverSpinUp(model, 2, redelivered: true);

            //The row went stale during the outage and was cleaned up before the next lookup.
            instanceManagement.LookupFailure = null;
            instanceManagement.Row = new GetServerInstanceFromPort();
            await DeliverSpinUp(model, 3, redelivered: true);

            Assert.Equal(new[] { (1UL, true), (2UL, true) }, model.Nacks);
            Assert.Equal(new ulong[] { 3 }, model.Acks);
            //Refused at the lookup: it never got as far as the instance limit, which would have cleaned the row up.
            Assert.Equal("GetZoneInstanceForSpinUp", instanceManagement.Calls.Last());
        }

        [Theory]
        [InlineData("400")]
        [InlineData("401")]
        public async Task SpinUp_WhoseLookupIsRejected_IsStillRequeuedOnceThenDropped(string failure)
        {
            int delays = 0;
            StartedListener(new FakeInstanceManagement { LookupFailure = failure }, out FakeModel model, (_, _) =>
            {
                delays++;
                return Task.CompletedTask;
            });

            await DeliverSpinUp(model, 1, redelivered: false);
            await DeliverSpinUp(model, 2, redelivered: true);

            Assert.Empty(model.Acks);
            Assert.Equal(new[] { (1UL, true), (2UL, false) }, model.Nacks);
            Assert.Equal(0, delays);
        }

        [Fact]
        public async Task Dispose_EndsTheWaitForTheNextLookup_AndLeavesTheCommandForTheBrokerToRequeue()
        {
            ServerLauncherMQListener listener = StartedListener(new FakeInstanceManagement { LookupFailure = "503" }, out FakeModel model,
                (_, stopping) => Task.Delay(Timeout.InfiniteTimeSpan, stopping));

            Task processing = DeliverSpinUp(model, 1, redelivered: false);
            Assert.False(processing.IsCompleted);

            listener.Dispose();
            await processing.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Empty(model.Acks);
            Assert.Empty(model.Nacks);
        }

        [Fact]
        public async Task SpinUp_InterruptedBeforeStart_IsRedeliveredAndStartsExactlyOneServer()
        {
            FakeModel model = FakeModel.Create();
            IZoneServerProcessesRepository processes = new ZoneServerProcessesRepository();
            var liveProcessIds = new HashSet<int>();
            int started = 0;
            bool crashBeforeStart = true;

            //Mirrors HandleServerSpinUpMessage: skip a zone instance that already runs, otherwise start and track it.
            Func<Task> spinUp = () =>
            {
                if (ServerLauncherMQListener.IsZoneInstanceAlreadyRunning(processes, 42, process => liveProcessIds.Contains(process.ProcessId)))
                {
                    return Task.CompletedTask;
                }

                if (crashBeforeStart)
                {
                    crashBeforeStart = false;
                    throw new InvalidOperationException("launcher went away before Process.Start");
                }

                started++;
                liveProcessIds.Add(1000 + started);
                processes.AddZoneServerProcess(new ZoneServerProcess { ZoneInstanceId = 42, ProcessId = 1000 + started });
                return Task.CompletedTask;
            };

            //First delivery dies before the server starts: not acked, back in the queue.
            await ServerLauncherMQListener.ProcessDelivery(model.Model, Delivery(1, redelivered: false), "spin-up", spinUp);
            Assert.Equal(0, started);
            Assert.Equal(new[] { (1UL, true) }, model.Nacks);

            //Redelivery starts the server.
            await ServerLauncherMQListener.ProcessDelivery(model.Model, Delivery(2, redelivered: true), "spin-up", spinUp);
            Assert.Equal(1, started);

            //Delivered again (the launcher died after starting but before acking): no second server.
            await ServerLauncherMQListener.ProcessDelivery(model.Model, Delivery(3, redelivered: true), "spin-up", spinUp);
            Assert.Equal(1, started);
            Assert.Equal(new ulong[] { 2, 3 }, model.Acks);
        }

        [Fact]
        public void IsZoneInstanceAlreadyRunning_IgnoresExitedProcesses()
        {
            IZoneServerProcessesRepository processes = new ZoneServerProcessesRepository();
            processes.AddZoneServerProcess(new ZoneServerProcess { ZoneInstanceId = 42, ProcessId = 1234 });

            Assert.True(ServerLauncherMQListener.IsZoneInstanceAlreadyRunning(processes, 42, _ => true));
            Assert.False(ServerLauncherMQListener.IsZoneInstanceAlreadyRunning(processes, 42, _ => false));
            Assert.False(ServerLauncherMQListener.IsZoneInstanceAlreadyRunning(processes, 43, _ => true));
        }

        private static GetServerInstanceFromPort MatchingRow()
        {
            return new GetServerInstanceFromPort { MapInstanceID = 42, WorldServerID = 7, Port = 7777, MapName = "Map" };
        }

        //A listener consuming from a fake broker. model is its spin-up channel. Its instance limit of 0 means it never starts a process.
        private static ServerLauncherMQListener StartedListener(FakeInstanceManagement instanceManagement, out FakeModel model, Func<TimeSpan, CancellationToken, Task> delay)
        {
            var options = new OWSInstanceLauncherOptions
            {
                OWSAPIKey = LauncherCustomerGuid.ToString(),
                LauncherGuid = Guid.NewGuid().ToString(),
                MaxNumberOfInstances = 0
            };
            var broker = new LauncherBrokerConnectTests.FakeBroker();
            var listener = new ServerLauncherMQListener(new LauncherBrokerConnectTests.FixedWritableOptions(options),
                Microsoft.Extensions.Options.Options.Create(new APIPathOptions()), instanceManagement, new ZoneServerProcessesRepository(),
                new OWSInstanceLauncherDataRepository(), broker.Factory, delay);
            listener.DoWork();
            model = broker.Models.Single(candidate => candidate.Consumers.Any(consumer => consumer.Queue == "ows.serverspinup.7.launcher"));
            return listener;
        }

        private static Task DeliverSpinUp(FakeModel model, ulong deliveryTag, bool redelivered)
        {
            byte[] body = new MQSpinUpServerMessage { CustomerGUID = LauncherCustomerGuid, WorldServerID = 7, ZoneInstanceID = 42, MapName = "Map", Port = 7777 }.Serialize();
            var consumer = (AsyncEventingBasicConsumer)Assert.Single(model.Consumers).Consumer;
            return consumer.HandleBasicDeliver("ctag-1", deliveryTag, redelivered, "ows.serverspinup", "ows.serverspinup.7", FakeProperties.Create(), body);
        }

        private static BasicDeliverEventArgs Delivery(ulong deliveryTag, bool redelivered)
        {
            return new BasicDeliverEventArgs { DeliveryTag = deliveryTag, Redelivered = redelivered, Body = Body };
        }

        /// <summary>Instance Management as the launcher sees it. LookupFailure is how the spin-up lookup fails, or null when it answers with Row, which is empty when there is no such row.</summary>
        private sealed class FakeInstanceManagement : HttpMessageHandler, IHttpClientFactory
        {
            public string LookupFailure { get; set; }
            public GetServerInstanceFromPort Row { get; set; } = MatchingRow();
            public List<string> Calls { get; } = new();

            public HttpClient CreateClient(string name) =>
                new HttpClient(this, disposeHandler: false) { BaseAddress = new Uri("http://localhost/") };

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                string endpoint = request.RequestUri.Segments.Last();
                Calls.Add(endpoint);

                return endpoint switch
                {
                    "StartInstanceLauncher" => Respond(HttpStatusCode.OK, "7"),
                    "GetZoneInstanceForSpinUp" => LookupFailure switch
                    {
                        null => Respond(HttpStatusCode.OK, System.Text.Json.JsonSerializer.Serialize(Row)),
                        "no response" => throw new HttpRequestException("connection refused"),
                        //What HttpClient throws when its Timeout elapses.
                        "timeout" => throw new TaskCanceledException("timed out", new TimeoutException()),
                        _ => Respond((HttpStatusCode)int.Parse(LookupFailure), "")
                    },
                    _ => Respond(HttpStatusCode.OK, "{\"success\":true}")
                };
            }

            private static Task<HttpResponseMessage> Respond(HttpStatusCode statusCode, string body) =>
                Task.FromResult(new HttpResponseMessage(statusCode) { Content = new StringContent(body) });
        }

        private sealed class FixedCustomerGuid : IHeaderCustomerGUID
        {
            public Guid CustomerGUID { get; set; } = Guid.NewGuid();
        }

        private sealed class RecordingSpinUpRequest : SpinUpServerInstanceRequest
        {
            public Exception PublishFailure { get; set; }

            public List<MQSpinUpServerMessage> Published { get; } = new();

            protected override void PublishSpinUpMessage(MQSpinUpServerMessage serverSpinUpMessage)
            {
                if (PublishFailure != null)
                {
                    throw PublishFailure;
                }

                Published.Add(serverSpinUpMessage);
            }
        }

        /// <summary>Answers GetZoneInstanceForSpinUp from one row, like the real lookup: null for any other ID. Nothing else is called.</summary>
        public class FakeInstanceManagementRepository : DispatchProxy
        {
            private GetServerInstanceFromPort _row;

            public static IInstanceManagementRepository Returning(GetServerInstanceFromPort row)
            {
                IInstanceManagementRepository repository = Create<IInstanceManagementRepository, FakeInstanceManagementRepository>();
                ((FakeInstanceManagementRepository)(object)repository)._row = row;
                return repository;
            }

            protected override object Invoke(MethodInfo targetMethod, object[] args)
            {
                Assert.Equal(nameof(IInstanceManagementRepository.GetZoneInstanceForSpinUp), targetMethod.Name);
                return Task.FromResult((int)args[1] == _row.MapInstanceID ? _row : null);
            }
        }

        /// <summary>IBasicProperties as a plain property bag.</summary>
        public class FakeProperties : DispatchProxy
        {
            private readonly Dictionary<string, object> _values = new();

            public static IBasicProperties Create() => Create<IBasicProperties, FakeProperties>();

            protected override object Invoke(MethodInfo targetMethod, object[] args)
            {
                if (targetMethod.Name.StartsWith("set_"))
                {
                    _values[targetMethod.Name.Substring(4)] = args[0];
                    return null;
                }

                if (targetMethod.Name.StartsWith("get_") && _values.TryGetValue(targetMethod.Name.Substring(4), out object value))
                {
                    return value;
                }

                return targetMethod.ReturnType.IsValueType && targetMethod.ReturnType != typeof(void)
                    ? Activator.CreateInstance(targetMethod.ReturnType)
                    : null;
            }
        }

        /// <summary>Records the IModel calls these tests care about; anything else is a no-op.</summary>
        public class FakeModel : DispatchProxy
        {
            public sealed record Published(string Exchange, string RoutingKey, bool Mandatory, IBasicProperties Properties);

            public sealed record DeclaredQueue(string Name, bool Durable, bool Exclusive, bool AutoDelete);

            public IModel Model { get; private set; }
            public bool ReturnUnroutable { get; set; }
            public Exception ConfirmFailure { get; set; }
            public Exception ConfirmSelectFailure { get; set; }
            public bool ConfirmSelected { get; private set; }
            public bool WaitedForConfirms { get; private set; }
            public List<Published> Publishes { get; } = new();
            public List<DeclaredQueue> Queues { get; } = new();
            public List<(string Queue, string Exchange, string RoutingKey)> Bindings { get; } = new();
            public List<EventHandler<BasicReturnEventArgs>> ReturnHandlers { get; } = new();
            public List<ulong> Acks { get; } = new();
            public List<(ulong DeliveryTag, bool Requeue)> Nacks { get; } = new();
            public List<(string Queue, bool AutoAck, IBasicConsumer Consumer)> Consumers { get; } = new();

            public static FakeModel Create()
            {
                IModel model = Create<IModel, FakeModel>();
                var fake = (FakeModel)(object)model;
                fake.Model = model;
                return fake;
            }

            protected override object Invoke(MethodInfo targetMethod, object[] args)
            {
                switch (targetMethod.Name)
                {
                    case "ConfirmSelect":
                        if (ConfirmSelectFailure != null)
                        {
                            throw ConfirmSelectFailure;
                        }
                        ConfirmSelected = true;
                        return null;
                    case "add_BasicReturn":
                        ReturnHandlers.Add((EventHandler<BasicReturnEventArgs>)args[0]);
                        return null;
                    case "remove_BasicReturn":
                        ReturnHandlers.Remove((EventHandler<BasicReturnEventArgs>)args[0]);
                        return null;
                    case "CreateBasicProperties":
                        return FakeProperties.Create();
                    case "BasicPublish":
                        Publishes.Add(new Published((string)args[0], (string)args[1], (bool)args[2], (IBasicProperties)args[3]));
                        if (ReturnUnroutable && (bool)args[2])
                        {
                            foreach (var handler in ReturnHandlers.ToList())
                            {
                                handler(Model, new BasicReturnEventArgs { ReplyCode = 312, ReplyText = "NO_ROUTE", Exchange = (string)args[0], RoutingKey = (string)args[1] });
                            }
                        }
                        return null;
                    case "WaitForConfirmsOrDie":
                        WaitedForConfirms = true;
                        if (ConfirmFailure != null)
                        {
                            throw ConfirmFailure;
                        }
                        return null;
                    case "QueueDeclare":
                        Queues.Add(new DeclaredQueue((string)args[0], (bool)args[1], (bool)args[2], (bool)args[3]));
                        return new QueueDeclareOk((string)args[0], 0, 0);
                    case "QueueBind":
                        Bindings.Add(((string)args[0], (string)args[1], (string)args[2]));
                        return null;
                    case "BasicAck":
                        Acks.Add((ulong)args[0]);
                        return null;
                    case "BasicNack":
                        Nacks.Add(((ulong)args[0], (bool)args[2]));
                        return null;
                    case "BasicConsume":
                        //BasicConsume(queue, autoAck, consumerTag, noLocal, exclusive, arguments, consumer)
                        Consumers.Add(((string)args[0], (bool)args[1], (IBasicConsumer)args[6]));
                        return "ctag-" + Consumers.Count;
                    default:
                        return targetMethod.ReturnType.IsValueType && targetMethod.ReturnType != typeof(void)
                            ? Activator.CreateInstance(targetMethod.ReturnType)
                            : null;
                }
            }
        }
    }
}
