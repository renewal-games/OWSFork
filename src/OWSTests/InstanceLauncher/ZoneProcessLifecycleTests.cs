using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using OWSData.Repositories.Implementations.InMemory;
using OWSData.Repositories.Implementations.Local;
using OWSData.Repositories.Interfaces;
using OWSInstanceLauncher.Services;
using OWSShared;
using OWSShared.Interfaces;
using OWSShared.Options;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Xunit;

namespace OWSTests.InstanceLauncher
{
    // The shutdown test captures the process-wide Serilog logger.
    [CollectionDefinition(nameof(ZoneProcessLifecycleTests), DisableParallelization = true)]
    public class ZoneProcessLifecycleCollection { }

    /// <summary>
    /// Drives the real listener against real child processes. Startup uses a fake broker, then the tests call the
    /// command handlers directly.
    /// </summary>
    [Collection(nameof(ZoneProcessLifecycleTests))]
    public sealed class ZoneProcessLifecycleTests : IDisposable
    {
        private const int WorldServerId = 7;
        private const int NotRunningProcessId = int.MaxValue;

        private static readonly Guid CustomerGuid = Guid.NewGuid();
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

        private readonly List<Process> _bystanders = new();
        private readonly LockedZoneServerProcessesRepository _processes = new();
        private readonly RecordingHandler _http = new();
        private readonly string _serverDirectory = Directory.CreateTempSubdirectory("ows-fake-zone-").FullName;

        [Fact]
        public async Task ShutDown_LeavesAProcessWithAReusedPidRunning()
        {
            Process bystander = StartLongRunningProcess();
            _processes.AddZoneServerProcess(TrackedAs(1, bystander, ProcessStartStamp.Read(bystander) + 1));

            await Listener().HandleServerShutDownMessage(CustomerGuid, 1);

            Assert.False(bystander.HasExited);
            //The zone server itself is gone, so the row and the stale entry can both go.
            Assert.Contains(_http.Calls, path => path.EndsWith("CompleteZoneInstanceShutdown"));
            Assert.Empty(_processes.GetZoneServerProcesses());
        }

        [Fact]
        public async Task ShutDown_LeavesAProcessWithNoRecordedStampRunning()
        {
            Process bystander = StartLongRunningProcess();
            _processes.AddZoneServerProcess(TrackedAs(1, bystander, null));

            await Listener().HandleServerShutDownMessage(CustomerGuid, 1);

            Assert.False(bystander.HasExited);
            Assert.Contains(_http.Calls, path => path.EndsWith("CompleteZoneInstanceShutdown"));
            Assert.Empty(_processes.GetZoneServerProcesses());
        }

        [Fact]
        public async Task ShutDown_KillsTheProcessItStarted()
        {
            Process server = StartLongRunningProcess();
            _processes.AddZoneServerProcess(TrackedAs(1, server, ProcessStartStamp.Read(server)));

            await Listener().HandleServerShutDownMessage(CustomerGuid, 1);

            Assert.True(server.WaitForExit(Timeout));
            Assert.Contains(_http.Calls, path => path.EndsWith("CompleteZoneInstanceShutdown"));
        }

        [Fact]
        public void ShutDownAll_StopsTheLiveServerAfterADeadPid_AndSparesUnverifiedPids()
        {
            Process reusedPid = StartLongRunningProcess();
            Process noStamp = StartLongRunningProcess();
            Process server = StartLongRunningProcess();
            _processes.AddZoneServerProcess(new ZoneServerProcess { ZoneInstanceId = 1, ProcessId = NotRunningProcessId });
            _processes.AddZoneServerProcess(TrackedAs(2, reusedPid, ProcessStartStamp.Read(reusedPid) + 1));
            _processes.AddZoneServerProcess(TrackedAs(3, noStamp, null));
            _processes.AddZoneServerProcess(TrackedAs(4, server, ProcessStartStamp.Read(server)));

            Listener().ShutDownAllZoneServerInstances();

            Assert.True(server.WaitForExit(Timeout));
            Assert.False(reusedPid.HasExited);
            Assert.False(noStamp.HasExited);
        }

        [Fact]
        public void Dispose_StopsTheServers_WhenInstanceManagementCannotBeReached()
        {
            Process server = StartLongRunningProcess();
            _processes.AddZoneServerProcess(TrackedAs(1, server, ProcessStartStamp.Read(server)));
            ServerLauncherMQListener listener = Listener();
            _http.FailPathsEndingWith = "ShutDownInstanceLauncher";

            listener.Dispose();

            Assert.True(server.WaitForExit(Timeout));
        }

        [Fact]
        public void Dispose_LogsTheRefusedShutdownAndStopsTheServers()
        {
            Process server = StartLongRunningProcess();
            _processes.AddZoneServerProcess(TrackedAs(1, server, ProcessStartStamp.Read(server)));
            ServerLauncherMQListener listener = Listener();
            _http.ShutdownStatus = HttpStatusCode.InternalServerError;

            var errors = new ErrorLog();
            using var logger = new LoggerConfiguration().MinimumLevel.Error().WriteTo.Sink(errors).CreateLogger();
            var previous = Log.Logger;
            try
            {
                Log.Logger = logger;
                listener.Dispose();
            }
            finally
            {
                Log.Logger = previous;
            }

            Assert.True(server.WaitForExit(Timeout));
            Assert.Contains(errors.Events, e => e.RenderMessage().Contains("telling Instance Management")
                && e.Exception?.GetBaseException() is HttpRequestException { StatusCode: HttpStatusCode.InternalServerError });
        }

        [Theory]
        [InlineData("GetZoneInstanceForSpinUp")]
        [InlineData("ClaimZoneInstanceForSpinUp")]
        public async Task Dispose_DoesNotStartAServer_FromAnInFlightSpinUp(string heldPath)
        {
            ServerLauncherMQListener listener = Listener();
            _http.HoldPathsEndingWith = heldPath;
            Task spinUp = SpinUp(listener, 1, FreeUdpPort());
            await _http.ResponseHeld.Task.WaitAsync(Timeout);

            //Close waits for the handler, so disposal cannot rely on RabbitMQ abandoning callbacks.
            var closing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            IModel channel = DispatchProxy.Create<IModel, ClosingChannel>();
            ((ClosingChannel)channel).CloseAction = () =>
            {
                closing.TrySetResult();
                spinUp.WaitAsync(Timeout).GetAwaiter().GetResult();
            };
            typeof(ServerLauncherMQListener).GetField("serverSpinUpChannel", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(listener, channel);

            Task disposal = Task.Run(listener.Dispose);
            try
            {
                //The channel closes after the shutdown snapshot, so the response is still held when that is taken.
                await closing.Task.WaitAsync(Timeout);
            }
            finally
            {
                _http.ReleaseHeldResponse.TrySetResult();
                await Task.WhenAll(spinUp, disposal).WaitAsync(Timeout);
            }

            Assert.Empty(_processes.GetZoneServerProcesses());
        }

        public class ClosingChannel : DispatchProxy
        {
            public Action CloseAction { get; set; }

            protected override object Invoke(MethodInfo targetMethod, object[] args)
            {
                if (targetMethod.Name == nameof(IModel.Close))
                {
                    CloseAction();
                    return null;
                }

                throw new NotSupportedException(targetMethod.Name);
            }
        }

        [Fact]
        public async Task SpinUp_TwiceForOneZoneInstanceOnDifferentPorts_StartsOneServer()
        {
            ServerLauncherMQListener listener = Listener();

            await SpinUp(listener, 1, FreeUdpPort());
            ZoneServerProcess first = Assert.Single(_processes.GetZoneServerProcesses());
            //The row matches the second port too, so it is the running server that stops this one.
            await SpinUp(listener, 1, FreeUdpPort());

            ZoneServerProcess tracked = Assert.Single(_processes.GetZoneServerProcesses());
            Assert.Equal(first.ProcessId, tracked.ProcessId);
            Assert.Equal(first.Port, tracked.Port);
            //The ignored duplicate must not renew the row.
            Assert.Single(_http.Calls, path => path.EndsWith("ClaimZoneInstanceForSpinUp"));
        }

        //#508: the row aged past the stale limit while the command was retried, so cleanup would delete it under the booting server.
        [Fact]
        public async Task SpinUp_KeptThroughAnOutage_StartsNothingAndIsAcked_WhenItsRowWentStale()
        {
            ServerLauncherMQListener listener = Listener();
            int port = FreeUdpPort();
            var channel = LauncherCommandDeliveryTests.FakeModel.Create();
            Task Deliver(ulong deliveryTag) => ServerLauncherMQListener.ProcessDelivery(channel.Model,
                new BasicDeliverEventArgs { DeliveryTag = deliveryTag, Redelivered = deliveryTag > 1 }, "spin-up",
                () => SpinUp(listener, 1, port), (_, _) => Task.CompletedTask);

            _http.FailPathsEndingWith = "GetZoneInstanceForSpinUp";
            await Deliver(1);
            Assert.Equal(new[] { (1UL, true) }, channel.Nacks);

            //The row still exists and matches, but it can't be claimed any more.
            _http.FailPathsEndingWith = null;
            _http.RefuseClaims = true;
            await Deliver(2);

            Assert.Empty(_processes.GetZoneServerProcesses());
            Assert.Equal(new ulong[] { 2 }, channel.Acks);
            Assert.Single(channel.Nacks);
            AssertNoRowWasCleanedUp();
        }

        [Fact]
        public async Task SpinUp_WhenTheClaimIsNotAnswered_StartsNothingUntilItIs()
        {
            ServerLauncherMQListener listener = Listener();
            int port = FreeUdpPort();
            _http.FailPathsEndingWith = "ClaimZoneInstanceForSpinUp";

            await Assert.ThrowsAsync<SpinUpLookupUnavailableException>(() => SpinUp(listener, 1, port));

            Assert.Empty(_processes.GetZoneServerProcesses());
            AssertNoRowWasCleanedUp();

            _http.FailPathsEndingWith = null;
            await SpinUp(listener, 1, port);

            Assert.Single(_processes.GetZoneServerProcesses());
        }

        [Fact]
        public async Task SpinUp_StartsAServer_WhenTheTrackedPidWasReused()
        {
            Process bystander = StartLongRunningProcess();
            _processes.AddZoneServerProcess(TrackedAs(1, bystander, ProcessStartStamp.Read(bystander) + 1));

            await SpinUp(Listener(), 1, FreeUdpPort());

            ZoneServerProcess tracked = Assert.Single(_processes.GetZoneServerProcesses());
            Assert.NotEqual(bystander.Id, tracked.ProcessId);
            Assert.False(bystander.HasExited);
        }

        [Theory]
        [InlineData(WorldServerId, 1, -1)]
        [InlineData(WorldServerId, 1, 0)]
        [InlineData(WorldServerId, 1, 65536)]
        [InlineData(WorldServerId, 0, 7777)]
        [InlineData(WorldServerId, -1, 7777)]
        [InlineData(WorldServerId + 1, 1, 7777)]
        public async Task SpinUp_WithInvalidValues_StartsNothingAndDoesNotThrow(int worldServerId, int zoneInstanceId, int port)
        {
            await Listener().HandleServerSpinUpMessage(CustomerGuid, worldServerId, zoneInstanceId, "Map", port);

            Assert.Empty(_processes.GetZoneServerProcesses());
            //The command can't be trusted to name the right row, so it must not clean one up either.
            AssertNoRowWasCleanedUp();
        }

        [Theory]
        [InlineData(WorldServerId + 1, "Map", 0)] //The row belongs to another launcher.
        [InlineData(WorldServerId, "OtherMap", 0)] //The row is for another map.
        [InlineData(WorldServerId, "Map", 1)] //The row was given another port.
        public async Task SpinUp_ThatDoesNotMatchItsRow_StartsNothingAndCleansUpNothing(int rowWorldServerId, string rowMapName, int rowPortOffset)
        {
            int port = FreeUdpPort();
            _http.Rows[1] = new { MapInstanceID = 1, WorldServerID = rowWorldServerId, MapName = rowMapName, Port = port + rowPortOffset };

            await Listener().HandleServerSpinUpMessage(CustomerGuid, WorldServerId, 1, "Map", port);

            Assert.Empty(_processes.GetZoneServerProcesses());
            Assert.Contains(_http.Calls, path => path.EndsWith("GetZoneInstanceForSpinUp"));
            AssertNoRowWasCleanedUp();
        }

        [Fact]
        public async Task SpinUp_ForARowThisCustomerDoesNotHave_StartsNothingAndCleansUpNothing()
        {
            await Listener().HandleServerSpinUpMessage(CustomerGuid, WorldServerId, 1, "Map", FreeUdpPort());

            Assert.Empty(_processes.GetZoneServerProcesses());
            AssertNoRowWasCleanedUp();
        }

        [Fact]
        public async Task SpinUp_ThatDoesNotMatchItsRow_AtTheInstanceLimit_CleansUpNothing()
        {
            Process running = StartLongRunningProcess();
            _processes.AddZoneServerProcess(TrackedAs(1, running, ProcessStartStamp.Read(running)));

            await Listener(maxNumberOfInstances: 1).HandleServerSpinUpMessage(CustomerGuid, WorldServerId, 2, "Map", FreeUdpPort());

            AssertNoRowWasCleanedUp();
        }

        [Fact]
        public async Task SpinUp_WhenTheRowCannotBeLookedUp_StartsNothingAndThrowsSoItIsRetried()
        {
            ServerLauncherMQListener listener = Listener();
            _http.FailPathsEndingWith = "GetZoneInstanceForSpinUp";

            await Assert.ThrowsAsync<SpinUpLookupUnavailableException>(() => listener.HandleServerSpinUpMessage(CustomerGuid, WorldServerId, 1, "Map", FreeUdpPort()));

            Assert.Empty(_processes.GetZoneServerProcesses());
            AssertNoRowWasCleanedUp();
        }

        [Fact]
        public async Task SpinUp_AtTheInstanceLimit_StartsNothingAndCleansUpTheRow()
        {
            Process running = StartLongRunningProcess();
            _processes.AddZoneServerProcess(TrackedAs(1, running, ProcessStartStamp.Read(running)));

            await SpinUp(Listener(maxNumberOfInstances: 1), 2, FreeUdpPort());

            Assert.Equal(1, Assert.Single(_processes.GetZoneServerProcesses()).ZoneInstanceId);
            Assert.Contains(_http.Calls, path => path.EndsWith("CompleteZoneInstanceShutdown"));
        }

        [Theory]
        [InlineData(HttpStatusCode.InternalServerError, true)]
        [InlineData(HttpStatusCode.OK, false)]
        public async Task SpinUp_AtTheInstanceLimit_SkipsCompletionWhenStatusChangeIsRefused(HttpStatusCode status, bool success)
        {
            Process running = StartLongRunningProcess();
            _processes.AddZoneServerProcess(TrackedAs(1, running, ProcessStartStamp.Read(running)));
            _http.StatusChangeReply = (status, success);

            await SpinUp(Listener(maxNumberOfInstances: 1), 2, FreeUdpPort());

            Assert.Contains(_http.Calls, path => path.EndsWith("SetZoneInstanceStatus"));
            Assert.DoesNotContain(_http.Calls, path => path.EndsWith("CompleteZoneInstanceShutdown"));
        }

        [Fact]
        public async Task SpinUp_ExitedServerDoesNotCountAgainstTheLimit()
        {
            _processes.AddZoneServerProcess(new ZoneServerProcess { ZoneInstanceId = 1, ProcessId = NotRunningProcessId });

            await SpinUp(Listener(maxNumberOfInstances: 1), 2, FreeUdpPort());

            Assert.Contains(_processes.GetZoneServerProcesses(), process => process.ZoneInstanceId == 2);
        }

        [Fact]
        public async Task ExitedServer_RemovesItsEntry()
        {
            await SpinUp(Listener(), 1, FreeUdpPort());
            ZoneServerProcess tracked = Assert.Single(_processes.GetZoneServerProcesses());

            //A real spin-up records what later identifies the server.
            Assert.Equal(TrackedZoneProcessState.Running, TrackedZoneProcess.GetState(tracked));

            using (Process server = Process.GetProcessById(tracked.ProcessId))
            {
                server.Kill(entireProcessTree: true);
            }

            await WaitUntil(() => _processes.GetZoneServerProcesses().Count == 0);
        }

        [Fact]
        public void TrackedProcess_OnlyAnExactStampIsRunning()
        {
            Process process = StartLongRunningProcess();
            long stamp = ProcessStartStamp.Read(process);

            Assert.Equal(TrackedZoneProcessState.Running, TrackedZoneProcess.GetState(TrackedAs(1, process, stamp)));
            Assert.Equal(TrackedZoneProcessState.Unverified, TrackedZoneProcess.GetState(TrackedAs(1, process, null)));
            Assert.Equal(TrackedZoneProcessState.Unverified, TrackedZoneProcess.GetState(TrackedAs(1, process, stamp + 1)));
            Assert.Equal(TrackedZoneProcessState.Unverified, TrackedZoneProcess.GetState(TrackedAs(1, process, stamp - 1)));
            Assert.Equal(TrackedZoneProcessState.Gone, TrackedZoneProcess.GetState(new ZoneServerProcess { ProcessId = NotRunningProcessId }));
        }

        [Fact]
        public void ProcessStartStamp_ReadsTheSameValueEachTime()
        {
            Process process = StartLongRunningProcess();

            using Process sameProcess = Process.GetProcessById(process.Id);

            Assert.Equal(ProcessStartStamp.Read(process), ProcessStartStamp.Read(sameProcess));
        }

        [Theory]
        [InlineData("1234 (sleep) S 1 1234 1234 0 -1 4194304 75 0 0 0 0 0 0 0 20 0 1 0 987654 5586944 188 18446744073709551615")]
        [InlineData("1234 (zone (server) x) S 1 1234 1234 0 -1 4194304 75 0 0 0 0 0 0 0 20 0 1 0 987654 5586944 188 18446744073709551615")]
        public void ProcessStartStamp_ParsesLinuxStartTime_WhateverTheCommandNameContains(string stat)
        {
            Assert.Equal(987654, ProcessStartStamp.ParseLinuxStat(stat));
        }

        [Fact]
        public void PersistentRepository_OnLoad_KeepsOnlyEntriesWhoseStampMatches()
        {
            Process process = StartLongRunningProcess();
            long stamp = ProcessStartStamp.Read(process);
            string file = Path.Combine(AppContext.BaseDirectory, "zone-server-processes.json");
            File.WriteAllText(file, JsonSerializer.Serialize(new[]
            {
                TrackedAs(1, process, stamp),
                TrackedAs(2, process, stamp + 1),
                TrackedAs(3, process, null)
            }));

            try
            {
                var loaded = new PersistentZoneServerProcessesRepository();

                Assert.Equal(1, Assert.Single(loaded.GetZoneServerProcesses()).ZoneInstanceId);
            }
            finally
            {
                File.Delete(file);
            }
        }

        [Fact]
        public async Task PersistentRepository_WhenASaveFailsPartway_StillTracksAndStopsTheCommittedServer()
        {
            Process server = StartLongRunningProcess();
            Process laterServer = StartLongRunningProcess();
            string file = Path.Combine(_serverDirectory, "zone-server-processes.json");
            new PersistentZoneServerProcessesRepository(file).AddZoneServerProcess(TrackedAs(1, server, ProcessStartStamp.Read(server)));
            string committed = File.ReadAllText(file);

            //Half the bytes reach the disk, then the write fails, as with a full disk or a crash mid-save.
            var faulted = new PersistentZoneServerProcessesRepository(file, path => new TornWriteStream(path));
            faulted.AddZoneServerProcess(TrackedAs(2, laterServer, ProcessStartStamp.Read(laterServer)));

            Assert.Equal(committed, File.ReadAllText(file));
            await AssertReloadedMapStillStops(file, server);
        }

        [Fact]
        public async Task PersistentRepository_WhenTheLiveMapIsTorn_FallsBackToTheBackup()
        {
            Process server = StartLongRunningProcess();
            Process laterServer = StartLongRunningProcess();
            string file = Path.Combine(_serverDirectory, "zone-server-processes.json");
            var processes = new PersistentZoneServerProcessesRepository(file);
            processes.AddZoneServerProcess(TrackedAs(1, server, ProcessStartStamp.Read(server)));
            processes.AddZoneServerProcess(TrackedAs(2, laterServer, ProcessStartStamp.Read(laterServer)));

            //What an in-place write leaves behind when the box loses power partway through.
            byte[] live = File.ReadAllBytes(file);
            File.WriteAllBytes(file, live.Take(live.Length / 2).ToArray());

            await AssertReloadedMapStillStops(file, server);
        }

        //A launcher restarted on the map still knows the server, so a shutdown stops it rather than leaving it holding its port.
        private async Task AssertReloadedMapStillStops(string file, Process server)
        {
            var reloaded = new PersistentZoneServerProcessesRepository(file);
            Assert.Equal(server.Id, reloaded.FindZoneServerProcessId(1));

            await Listener(processes: reloaded).HandleServerShutDownMessage(CustomerGuid, 1);

            Assert.True(server.WaitForExit(Timeout));
        }

        public static IEnumerable<object[]> Repositories()
        {
            yield return new object[] { new ZoneServerProcessesRepository() };
            yield return new object[] { new PersistentZoneServerProcessesRepository() };
        }

        [Theory]
        [MemberData(nameof(Repositories))]
        public void RemoveByProcessId_KeepsAnEntryThatTracksAnotherProcess(IZoneServerProcessesRepository processes)
        {
            processes.AddZoneServerProcess(new ZoneServerProcess { ZoneInstanceId = 1, ProcessId = 200 });

            processes.RemoveZoneServerProcess(1, 100);
            Assert.Equal(200, processes.FindZoneServerProcessId(1));

            processes.RemoveZoneServerProcess(1, 200);
            Assert.Equal(-1, processes.FindZoneServerProcessId(1));
        }

        public void Dispose()
        {
            foreach (int processId in _processes.GetZoneServerProcesses().Select(process => process.ProcessId).Where(id => id != NotRunningProcessId))
            {
                try
                {
                    using Process process = Process.GetProcessById(processId);
                    process.Kill(entireProcessTree: true);
                }
                catch (Exception)
                {
                    //Already gone.
                }
            }

            foreach (Process process in _bystanders)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(Timeout);
                }
                catch (Exception)
                {
                    //Already gone.
                }

                process.Dispose();
            }

            try
            {
                Directory.Delete(_serverDirectory, recursive: true);
            }
            catch (IOException)
            {
                //A killed fake server may still hold its script briefly; it is only a temp file.
            }
        }

        //A spin-up for a row that exists and matches.
        private Task SpinUp(ServerLauncherMQListener listener, int zoneInstanceId, int port)
        {
            _http.Rows[zoneInstanceId] = new { MapInstanceID = zoneInstanceId, WorldServerID = WorldServerId, MapName = "Map", Port = port };
            return listener.HandleServerSpinUpMessage(CustomerGuid, WorldServerId, zoneInstanceId, "Map", port);
        }

        private void AssertNoRowWasCleanedUp()
        {
            Assert.DoesNotContain(_http.Calls, path => path.EndsWith("SetZoneInstanceStatus") || path.EndsWith("CompleteZoneInstanceShutdown"));
        }

        private ServerLauncherMQListener Listener(int maxNumberOfInstances = 10, IZoneServerProcessesRepository processes = null)
        {
            var options = new OWSInstanceLauncherOptions
            {
                OWSAPIKey = CustomerGuid.ToString(),
                LauncherGuid = Guid.NewGuid().ToString(),
                MaxNumberOfInstances = maxNumberOfInstances
            };
            ConfigureFakeServer(options);

            var broker = new LauncherBrokerConnectTests.FakeBroker();
            var listener = new ServerLauncherMQListener(new FixedWritableOptions(options), Microsoft.Extensions.Options.Options.Create(new APIPathOptions()),
                new StubHttpClientFactory(_http), processes ?? _processes, new OWSInstanceLauncherDataRepository(), broker.Factory);
            listener.DoWork();
            return listener;
        }

        //A dedicated server that ignores its arguments and stays up until it is killed.
        private void ConfigureFakeServer(OWSInstanceLauncherOptions options)
        {
            if (OperatingSystem.IsWindows())
            {
                options.PathToDedicatedServer = Path.Combine(_serverDirectory, "fake-zone-server.cmd");
                File.WriteAllText(options.PathToDedicatedServer, "@ping -n 300 127.0.0.1 > nul\r\n");
                return;
            }

            //The script is passed to sh instead of being executed itself: writing an executable and starting it straight
            //away can fail with "text file busy" while another test forks.
            string script = Path.Combine(_serverDirectory, "fake-zone-server.sh");
            File.WriteAllText(script, "exec sleep 300\n");
            options.PathToDedicatedServer = "/bin/sh";
            options.IsServerEditor = true;
            options.PathToUProject = script;
        }

        //A process a test tracks either as its own zone server or as an unrelated one that was given a reused PID.
        private Process StartLongRunningProcess()
        {
            var startInfo = OperatingSystem.IsWindows()
                ? new ProcessStartInfo("ping", "-n 300 127.0.0.1")
                : new ProcessStartInfo("sleep", "300");
            startInfo.UseShellExecute = false;
            startInfo.RedirectStandardOutput = true;
            startInfo.CreateNoWindow = true;

            Process process = Process.Start(startInfo);
            _bystanders.Add(process);
            return process;
        }

        private static ZoneServerProcess TrackedAs(int zoneInstanceId, Process process, long? startStamp)
        {
            return new ZoneServerProcess { ZoneInstanceId = zoneInstanceId, MapName = "Map", Port = 7777, ProcessId = process.Id, ProcessStartStamp = startStamp };
        }

        private static int FreeUdpPort()
        {
            using var udpClient = new UdpClient(0);
            return ((IPEndPoint)udpClient.Client.LocalEndPoint).Port;
        }

        private static async Task WaitUntil(Func<bool> condition)
        {
            DateTime deadline = DateTime.UtcNow + Timeout;
            while (!condition())
            {
                Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for the condition.");
                await Task.Delay(50);
            }
        }

        //Writes the first half of a save, then fails.
        private sealed class TornWriteStream : FileStream
        {
            public TornWriteStream(string path)
                : base(path, FileMode.Create, FileAccess.Write, FileShare.None)
            {
            }

            public override void Write(byte[] buffer, int offset, int count)
            {
                base.Write(buffer, offset, count / 2);
                base.Flush();
                throw new IOException("Simulated failure partway through the save.");
            }
        }

        private sealed class FixedWritableOptions : IWritableOptions<OWSInstanceLauncherOptions>
        {
            public FixedWritableOptions(OWSInstanceLauncherOptions value)
            {
                Value = value;
            }

            public OWSInstanceLauncherOptions Value { get; }

            public void Update(Action<OWSInstanceLauncherOptions> applyChanges) => applyChanges(Value);
        }

        //Exited handlers run on the thread pool, so unlike the in-memory repository this one can be used from several threads.
        private sealed class LockedZoneServerProcessesRepository : IZoneServerProcessesRepository
        {
            private readonly object _lock = new();
            private readonly List<ZoneServerProcess> _processes = new();

            public void AddZoneServerProcess(ZoneServerProcess zoneServerProcess)
            {
                lock (_lock)
                {
                    _processes.RemoveAll(process => process.ZoneInstanceId == zoneServerProcess.ZoneInstanceId);
                    _processes.Add(zoneServerProcess);
                }
            }

            public List<ZoneServerProcess> GetZoneServerProcesses()
            {
                lock (_lock)
                {
                    return _processes.ToList();
                }
            }

            public int FindZoneServerProcessId(int zoneInstanceId)
            {
                lock (_lock)
                {
                    return _processes.Find(process => process.ZoneInstanceId == zoneInstanceId)?.ProcessId ?? -1;
                }
            }

            public void RemoveZoneServerProcess(int zoneInstanceId)
            {
                lock (_lock)
                {
                    _processes.RemoveAll(process => process.ZoneInstanceId == zoneInstanceId);
                }
            }

            public void RemoveZoneServerProcess(int zoneInstanceId, int processId)
            {
                lock (_lock)
                {
                    _processes.RemoveAll(process => process.ZoneInstanceId == zoneInstanceId && process.ProcessId == processId);
                }
            }
        }

        private sealed class ErrorLog : ILogEventSink
        {
            public System.Collections.Concurrent.ConcurrentQueue<LogEvent> Events { get; } = new();
            public void Emit(LogEvent logEvent) => Events.Enqueue(logEvent);
        }

        private sealed class RecordingHandler : HttpMessageHandler
        {
            private readonly List<string> _calls = new();

            //What GetZoneInstanceForSpinUp returns, by zone instance. Any other instance comes back empty, like the real endpoint.
            public Dictionary<int, object> Rows { get; } = new();

            public string FailPathsEndingWith { get; set; }
            public HttpStatusCode ShutdownStatus { get; set; } = HttpStatusCode.OK;
            public (HttpStatusCode Status, bool Success) StatusChangeReply { get; set; } = (HttpStatusCode.OK, true);

            //Answers ClaimZoneInstanceForSpinUp as for a row that went stale.
            public bool RefuseClaims { get; set; }

            //Requests to this path are answered only once ReleaseHeldResponse completes.
            public string HoldPathsEndingWith { get; set; }
            public TaskCompletionSource ResponseHeld { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource ReleaseHeldResponse { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public List<string> Calls
            {
                get
                {
                    lock (_calls)
                    {
                        return _calls.ToList();
                    }
                }
            }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                string path = request.RequestUri.AbsolutePath;
                lock (_calls)
                {
                    _calls.Add(path);
                }

                if (FailPathsEndingWith != null && path.EndsWith(FailPathsEndingWith))
                {
                    throw new HttpRequestException("Instance Management is down.");
                }

                if (HoldPathsEndingWith != null && path.EndsWith(HoldPathsEndingWith))
                {
                    ResponseHeld.TrySetResult();
                    await ReleaseHeldResponse.Task.WaitAsync(cancellationToken);
                }

                if (path.EndsWith("ShutDownInstanceLauncher"))
                {
                    return new HttpResponseMessage(ShutdownStatus);
                }

                if (path.EndsWith("SetZoneInstanceStatus"))
                {
                    return new HttpResponseMessage(StatusChangeReply.Status)
                    {
                        Content = new StringContent(JsonSerializer.Serialize(new { success = StatusChangeReply.Success }))
                    };
                }

                if (path.EndsWith("GetZoneInstanceForSpinUp"))
                {
                    Rows.TryGetValue(int.Parse(await request.Content.ReadAsStringAsync(cancellationToken)), out object row);

                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(JsonSerializer.Serialize(row ?? new { MapInstanceID = 0 }), Encoding.UTF8, "application/json")
                    };
                }

                if (RefuseClaims && path.EndsWith("ClaimZoneInstanceForSpinUp"))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("{\"Success\":false,\"ErrorMessage\":\"stale\"}", Encoding.UTF8, "application/json")
                    };
                }

                if (path.EndsWith("StartInstanceLauncher"))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(WorldServerId.ToString()) };
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"Success\":true,\"ErrorMessage\":\"\"}", Encoding.UTF8, "application/json")
                };
            }
        }

        private sealed class StubHttpClientFactory : IHttpClientFactory
        {
            private readonly RecordingHandler _handler;

            public StubHttpClientFactory(RecordingHandler handler)
            {
                _handler = handler;
            }

            public HttpClient CreateClient(string name)
            {
                return new HttpClient(_handler, disposeHandler: false) { BaseAddress = new Uri("http://localhost/") };
            }
        }
    }
}
