using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using OWSData.Models;
using OWSData.Models.Composites;
using OWSData.Models.StoredProcs;
using OWSData.Repositories.Interfaces;
using OWSShared;
using OWSShared.Interfaces;
using OWSShared.Messages;
using OWSShared.Options;
using OWSShared.RequestPayloads;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Serilog;

namespace OWSInstanceLauncher.Services
{
    /// <summary>
    /// Instance Management could not answer the zone instance lookup or claim of a spin-up right now: no response, a timeout,
    /// or an HTTP 408, 429 or 5xx. Nothing has been started yet, so the command can safely be tried again.
    /// </summary>
    internal sealed class SpinUpLookupUnavailableException : Exception
    {
        public SpinUpLookupUnavailableException(string message, Exception innerException = null)
            : base(message, innerException)
        {
        }
    }

    public class ServerLauncherMQListener : IInstanceLauncherJob //BackgroundService
    {
        private const int CompleteZoneInstanceShutdownAttempts = 5;
        private static readonly TimeSpan CompleteZoneInstanceShutdownRetryDelay = TimeSpan.FromMilliseconds(500);
        internal static readonly TimeSpan SpinUpLookupRetryDelay = TimeSpan.FromSeconds(5);

        private IConnection connection;
        private IModel serverSpinUpChannel;
        private IModel serverShutDownChannel;
        private string serverSpinUpQueueName;
        private string serverShutDownQueueName;

        private readonly Guid _customerGUID;
        private readonly Guid _launcherGUID;
        private readonly IWritableOptions<OWSInstanceLauncherOptions> _owsInstanceLauncherOptions;
        private readonly IOptions<APIPathOptions> _owsAPIPathOptions;
        private readonly IHttpClientFactory _httpClientFactory;
        private readonly IZoneServerProcessesRepository _zoneServerProcessesRepository;
        private readonly IOWSInstanceLauncherDataRepository _owsInstanceLauncherDataRepository;
        private int _worldServerId;
        private readonly string _serverIP;
        private readonly int _MaxNumberOfInstances;
        private readonly string _InternalServerIP;
        private readonly int _StartingInstancePort;
        private readonly string _ServerRegion;

        private readonly IConnectionFactory _connectionFactory;
        //Serialize startup attempts and keep shutdown from racing an in-flight activation.
        private readonly object _startupLock = new object();
        private bool _launcherRegistered;
        //RabbitMQ callbacks can run during BasicConsume or Abort. Never hold this lock across broker calls.
        private readonly object _readinessLock = new object();
        private IConnection _consumerConnection;
        //Makes a spin-up's last _disposed check, process start and tracking one step that disposal can't land inside.
        //Not _startupLock: DoWork holds that across broker calls and HTTP requests. Never await or call the broker under this one.
        private readonly object _processLifecycleLock = new object();
        //Set under _startupLock and _processLifecycleLock together, so holding either is enough to read it.
        private bool _disposed;

        //Null outside tests, which means Task.Delay.
        private readonly Func<TimeSpan, CancellationToken, Task> _delay;
        //Cancelled by Dispose. Never disposed itself: a delivery still being handled may read its token afterwards.
        private readonly CancellationTokenSource _stopping = new CancellationTokenSource();

        public ServerLauncherMQListener(IWritableOptions<OWSInstanceLauncherOptions> owsInstanceLauncherOptions, IOptions<APIPathOptions> owsAPIPathOptions, IOptions<RabbitMQOptions> rabbitMQOptions, IHttpClientFactory httpClientFactory, IZoneServerProcessesRepository zoneServerProcessesRepository,
            IOWSInstanceLauncherDataRepository owsInstanceLauncherDataRepository)
            : this(owsInstanceLauncherOptions, owsAPIPathOptions, httpClientFactory, zoneServerProcessesRepository, owsInstanceLauncherDataRepository,
                  CreateConnectionFactory(rabbitMQOptions.Value))
        {
        }

        //Not public: SimpleInjector builds the listener through the single public constructor. Tests pass a fake broker, and a delay that doesn't sleep, here.
        internal ServerLauncherMQListener(IWritableOptions<OWSInstanceLauncherOptions> owsInstanceLauncherOptions, IOptions<APIPathOptions> owsAPIPathOptions, IHttpClientFactory httpClientFactory, IZoneServerProcessesRepository zoneServerProcessesRepository,
            IOWSInstanceLauncherDataRepository owsInstanceLauncherDataRepository, IConnectionFactory connectionFactory,
            Func<TimeSpan, CancellationToken, Task> delay = null)
        {
            _connectionFactory = connectionFactory;
            _delay = delay;
            _owsInstanceLauncherOptions = owsInstanceLauncherOptions;
            _owsAPIPathOptions = owsAPIPathOptions;
            _httpClientFactory = httpClientFactory;
            _zoneServerProcessesRepository = zoneServerProcessesRepository;
            _owsInstanceLauncherDataRepository = owsInstanceLauncherDataRepository;
            _customerGUID = Guid.Parse(owsInstanceLauncherOptions.Value.OWSAPIKey);
            if (String.IsNullOrEmpty(owsInstanceLauncherOptions.Value.LauncherGuid))
            {
                _launcherGUID = Guid.NewGuid();
                _owsInstanceLauncherOptions.Update(x => x.LauncherGuid = _launcherGUID.ToString());
                Log.Information($"New Launcher GUID Generated: {_launcherGUID}");
            }
            else
            {
                _launcherGUID = Guid.Parse(owsInstanceLauncherOptions.Value.LauncherGuid);
            }
            _serverIP = owsInstanceLauncherOptions.Value.ServerIP;
            _MaxNumberOfInstances = owsInstanceLauncherOptions.Value.MaxNumberOfInstances;
            _InternalServerIP = owsInstanceLauncherOptions.Value.InternalServerIP;
            _StartingInstancePort = owsInstanceLauncherOptions.Value.StartingInstancePort;
            _ServerRegion = owsInstanceLauncherOptions.Value.ServerRegion;

            //The shared ID signals readiness to the health monitor for this startup.
            _owsInstanceLauncherDataRepository.SetWorldServerID(0);
        }

        private static IConnectionFactory CreateConnectionFactory(RabbitMQOptions rabbitMQOptions)
        {
            return new ConnectionFactory()
            {
                HostName = rabbitMQOptions.RabbitMQHostName,
                Port = rabbitMQOptions.RabbitMQPort,
                UserName = rabbitMQOptions.RabbitMQUserName,
                Password = rabbitMQOptions.RabbitMQPassword,
                DispatchConsumersAsync = true
            };
        }

        //Throws if RabbitMQ can't be reached or the queues can't be declared; the caller closes whatever was opened.
        private void InitRabbitMQ()
        {
            Log.Information("Attempting to Register OWS Instance Launcher with RabbitMQ ServerSpinUp Queue...");

            // create connection
            connection = _connectionFactory.CreateConnection();

            // create channel for server spin up
            serverSpinUpChannel = connection.CreateModel();

            //A named, durable queue per World Server instead of an exclusive auto-delete one: commands this launcher
            //received but had not finished handling are still there after a crash or reconnect, and are delivered again.
            serverSpinUpQueueName = LauncherCommandChannel.DeclareLauncherQueue(serverSpinUpChannel, LauncherCommandChannel.SpinUpExchange, _worldServerId);
            serverSpinUpChannel.BasicQos(0, 1, false);


            // create channel for server shut down
            serverShutDownChannel = connection.CreateModel();

            serverShutDownQueueName = LauncherCommandChannel.DeclareLauncherQueue(serverShutDownChannel, LauncherCommandChannel.ShutDownExchange, _worldServerId);
            serverShutDownChannel.BasicQos(0, 1, false);
        }

        //TimedHostedService retries failed startup attempts and lost consumers, and checks the connection, every 10 seconds.
        public void DoWork()
        {
            lock (_startupLock)
            {
                lock (_readinessLock)
                {
                    if (_disposed)
                    {
                        return;
                    }
                    if (_consumerConnection != null)
                    {
                        SyncHeartbeatsWithConnection();
                        return;
                    }
                }

                if (!_launcherRegistered)
                {
                    RegisterInstanceLauncherRequest();
                    _launcherRegistered = true;
                }

                if (_worldServerId < 1)
                {
                    _worldServerId = StartInstanceLauncherRequest();
                }

                try
                {
                    //Retire the other consumer before replacing the pair.
                    CloseRabbitMQ();
                    InitRabbitMQ();
                    lock (_readinessLock)
                    {
                        _consumerConnection = connection;
                    }
                    StartConsumers();
                }
                catch (Exception ex)
                {
                    Log.Error($"Error connecting to RabbitMQ. This launcher receives no spin-up or shut-down commands until it connects; it will keep retrying.  Check that your can access RabbitMQ from your browser by going to: http://host.docker.internal:15672/  Use default username / password: dev / test.  If the page doesn't load check your Windows HOSTs file for the three entries that Docker Desktop is supposed to add on installation.  If the page does load, but you can't login, you probably have another copy of RabbitMQ already running.  Disable your copy of RabbitMQ and try again.  Error message: {ex.Message}");
                    //Start the next attempt from nothing, so a half-finished one can't leave a consumer behind to be doubled.
                    CloseRabbitMQ();
                    throw;
                }

                lock (_readinessLock)
                {
                    //The first consumer may have stopped while the second was starting.
                    if (_consumerConnection == null)
                    {
                        return;
                    }
                    _owsInstanceLauncherDataRepository.SetWorldServerID(_worldServerId);
                }
                Log.Information("Registered OWS Instance Launcher with RabbitMQ ServerSpinUp Queue Success!");
            }
        }

        //Automatic recovery owns a dropped connection, but until it succeeds this launcher receives no commands. Clearing the
        //shared ID stops the health monitor's heartbeats, so a long outage takes the launcher out of zone allocation.
        //Call with _readinessLock held and _consumerConnection set.
        private void SyncHeartbeatsWithConnection()
        {
            int readyWorldServerId = _consumerConnection.IsOpen ? _worldServerId : 0;
            if (_owsInstanceLauncherDataRepository.GetWorldServerID() == readyWorldServerId)
            {
                return;
            }

            _owsInstanceLauncherDataRepository.SetWorldServerID(readyWorldServerId);
            if (readyWorldServerId == 0)
            {
                Log.Warning("The RabbitMQ connection is down. Pausing launcher heartbeats until it recovers.");
            }
            else
            {
                Log.Information("The RabbitMQ connection recovered. Resuming launcher heartbeats.");
            }
        }

        private void CloseRabbitMQ()
        {
            if (connection != null)
            {
                lock (_readinessLock)
                {
                    _consumerConnection = null;
                }
                //Abort, not Close: it doesn't throw on a connection that is already broken, and its channels and consumers go with it.
                RunShutDownStep("aborting the RabbitMQ connection", connection.Abort);
            }

            connection = null;
            serverSpinUpChannel = null;
            serverShutDownChannel = null;
        }

        private void StartConsumers()
        {
            //Server Spin Up
            var serverSpinUpConsumer = new AsyncEventingBasicConsumer(serverSpinUpChannel);

            serverSpinUpConsumer.Received += (model, ea) => ProcessDelivery(serverSpinUpConsumer.Model, ea, "spin-up", async () =>
            {
                MQSpinUpServerMessage serverSpinUpMessage = MQSpinUpServerMessage.Deserialize(ea.Body.ToArray());
                Log.Information($"Server Spin Up Message Received: {serverSpinUpMessage.CustomerGUID} WorldServerID: {serverSpinUpMessage.WorldServerID} ZoneInstanceID: {serverSpinUpMessage.ZoneInstanceID} MapName: {serverSpinUpMessage.MapName} Port: {serverSpinUpMessage.Port} Redelivered: {ea.Redelivered}");
                await HandleServerSpinUpMessage(
                    serverSpinUpMessage.CustomerGUID,
                    serverSpinUpMessage.WorldServerID,
                    serverSpinUpMessage.ZoneInstanceID,
                    serverSpinUpMessage.MapName,
                    serverSpinUpMessage.Port);
            }, _delay, _stopping.Token);

            WatchConsumer(serverSpinUpConsumer, serverSpinUpQueueName);

            //Manual ack: a command is only removed from the queue once it has been handled (see ProcessDelivery).
            serverSpinUpChannel.BasicConsume(queue: serverSpinUpQueueName,
                                         autoAck: false,
                                         consumer: serverSpinUpConsumer);

            //Server Shut Down
            var serverShutDownConsumer = new AsyncEventingBasicConsumer(serverShutDownChannel);

            serverShutDownConsumer.Received += (model, ea) => ProcessDelivery(serverShutDownConsumer.Model, ea, "shut-down", async () =>
            {
                MQShutDownServerMessage serverShutDownMessage = MQShutDownServerMessage.Deserialize(ea.Body.ToArray());
                Log.Information($"Server Shut Down Message Received: {serverShutDownMessage.CustomerGUID} ZoneInstanceID: {serverShutDownMessage.ZoneInstanceID} Redelivered: {ea.Redelivered}");
                await HandleServerShutDownMessage(
                    serverShutDownMessage.CustomerGUID,
                    serverShutDownMessage.ZoneInstanceID
                );
            }, _delay, _stopping.Token);

            WatchConsumer(serverShutDownConsumer, serverShutDownQueueName);

            serverShutDownChannel.BasicConsume(queue: serverShutDownQueueName,
                                         autoAck: false,
                                         consumer: serverShutDownConsumer);
        }

        //Acks a command only after its handler finished, so a launcher that dies mid-handling leaves it in the queue to be
        //delivered again. A handler that throws is requeued once; if the redelivery throws too it is dropped, so one bad
        //command cannot loop forever. Handlers deal with their own expected failures (port conflict, bad path) and
        //return normally, which acks: retrying those would not help.
        //The exception is a spin-up whose lookup or claim Instance Management could not answer: it is requeued after a delay however
        //often that happens, so it outlasts the outage. Later spin-ups wait behind it (prefetch 1), but they need the same answers.
        public static async Task ProcessDelivery(IModel channel, BasicDeliverEventArgs ea, string commandName, Func<Task> handle,
            Func<TimeSpan, CancellationToken, Task> delay = null, CancellationToken stopping = default)
        {
            try
            {
                await handle();
            }
            catch (SpinUpLookupUnavailableException ex)
            {
                Log.Warning(ex, $"Server {commandName} command (delivery {ea.DeliveryTag}) could not be checked with Instance Management. Requeuing it in {SpinUpLookupRetryDelay.TotalSeconds} seconds.");

                try
                {
                    await (delay ?? Task.Delay)(SpinUpLookupRetryDelay, stopping);
                }
                catch (OperationCanceledException) when (stopping.IsCancellationRequested)
                {
                    //Left unacked: the broker requeues it when Dispose closes the channel. A nack would hand it straight back
                    //to this launcher, which is shutting down.
                    return;
                }

                channel.BasicNack(ea.DeliveryTag, multiple: false, requeue: true);
                return;
            }
            catch (Exception ex)
            {
                bool requeue = !ea.Redelivered;
                Log.Error(ex, $"Server {commandName} command (delivery {ea.DeliveryTag}) failed. {(requeue ? "Requeuing it for one more attempt." : "It already failed once, dropping it.")}");
                channel.BasicNack(ea.DeliveryTag, multiple: false, requeue: requeue);
                return;
            }

            channel.BasicAck(ea.DeliveryTag, multiple: false);
        }

        //Spin-up commands can be delivered more than once (a launcher that started the server but died before acking).
        //A zone instance whose tracked process is still running already has its server, so the duplicate is ignored.
        public static bool IsZoneInstanceAlreadyRunning(IZoneServerProcessesRepository zoneServerProcessesRepository, int zoneInstanceID, Func<ZoneServerProcess, bool> isProcessRunning)
        {
            ZoneServerProcess tracked = zoneServerProcessesRepository.GetZoneServerProcesses().Find(process => process.ZoneInstanceId == zoneInstanceID);

            return tracked != null && tracked.ProcessId > 0 && isProcessRunning(tracked);
        }

        //Normal allocation stays inside MaxNumberOfInstances (it picks a free port from that range), but SpinUpServerInstance
        //takes its IDs from the request, so the launcher enforces the limit itself. Exited servers don't use a slot.
        public static bool IsAtInstanceLimit(IZoneServerProcessesRepository zoneServerProcessesRepository, int maxNumberOfInstances, Func<ZoneServerProcess, bool> isProcessRunning)
        {
            return zoneServerProcessesRepository.GetZoneServerProcesses().Count(isProcessRunning) >= maxNumberOfInstances;
        }

        // OtherCustomFlags never goes through String.Format, so a literal brace in a path cannot break the spin-up.
        public static string ExpandCustomFlags(string otherCustomFlags, int zoneInstanceID, int port)
        {
            return otherCustomFlags.Trim()
                .Replace("{zoneinstanceid}", zoneInstanceID.ToString())
                .Replace("{port}", port.ToString());
        }

        public async Task HandleServerSpinUpMessage(Guid customerGUID, int worldServerID, int zoneInstanceID, string mapName, int port)
        {
            //mapName is the first token of the server's single Arguments string: a space adds UE switches, a '?' URL options.
            if (!ZoneMapName.IsValid(mapName))
            {
                Log.Error($"HandleServerSpinUpMessage - Refusing to start Zone Instance {zoneInstanceID}: map name is not in the allowed form (letters, digits, '_' and '/').");
                return;
            }

            Log.Information($"Starting up {customerGUID} : {worldServerID} : {mapName} : {port}");

            //Security Check on CustomerGUID
            if (_customerGUID != customerGUID)
            {
                Log.Error("HandleServerSpinUpMessage - Incoming CustomerGUID does not match OWSAPIKey in appsettings.json");
                return;
            }

            //RabbitMQ access is enough to publish a command, and CustomerGUID is not a secret, so the command must describe a
            //row this customer really has on this launcher. Until that is shown nothing about it can be trusted, including which
            //row it names, so no row is cleaned up. If one exists, health monitoring reclaims it once it goes stale.
            if (zoneInstanceID < 1 || !SpinUpPort.IsValid(port) || worldServerID != _worldServerId
                || !await SpinUpMatchesZoneInstanceRow(worldServerID, zoneInstanceID, mapName, port))
            {
                Log.Error($"HandleServerSpinUpMessage - Refusing to start Zone Instance {zoneInstanceID} on port {port} for World Server {worldServerID}: it does not match a zone instance of this launcher, which is World Server {_worldServerId}.");
                return;
            }

            //Before the port guard: a duplicate's port is held by the instance's own server, which is not a conflict.
            //One command is handled at a time (prefetch 1, acked after handling), so nothing can start between this check and the Add below.
            if (IsZoneInstanceAlreadyRunning(_zoneServerProcessesRepository, zoneInstanceID, TrackedZoneProcess.IsRunning))
            {
                Log.Warning($"HandleServerSpinUpMessage - Zone Instance {zoneInstanceID} already has a running server process. Ignoring the duplicate spin-up.");
                return;
            }

            if (IsAtInstanceLimit(_zoneServerProcessesRepository, _MaxNumberOfInstances, TrackedZoneProcess.IsRunning))
            {
                Log.Error($"HandleServerSpinUpMessage - Refusing to start Zone Instance {zoneInstanceID}: this launcher is already running its limit of {_MaxNumberOfInstances} instances. Marking the instance broken so it can be cleaned up.");
                await CleanUpFailedSpinUp(zoneInstanceID, "instance limit");
                return;
            }

            //string PathToDedicatedServer = "E:\\Program Files\\Epic Games\\UE_4.25\\Engine\\Binaries\\Win64\\UE4Editor.exe";
            //string ServerArguments = "\"C:\\OWS\\OpenWorldStarterPlugin\\OpenWorldStarter.uproject\" {0}?listen -server -log -nosteam -messaging -port={1}";

            //Port guard: never start a server on a port that is already bound (e.g. a leaked instance still holding it).
            //Starting anyway produces a process that fails its net bind and dies, leaving the DB instance orphaned.
            if (!IsUdpPortAvailable(port))
            {
                Log.Error($"HandleServerSpinUpMessage - Port {port} for Zone Instance {zoneInstanceID} is already in use. Aborting spin up and marking the instance broken so it can be cleaned up.");
                await CleanUpFailedSpinUp(zoneInstanceID, "port conflict");
                return;
            }

            //The command may have waited in the queue while its row aged, and a row that goes stale before the server's first
            //heartbeat is deleted or shut down under it. Last check before the start, so a command refused above doesn't keep
            //its row alive. A refused row is left to cleanup or to the shutdown that already owns it.
            if (!await ClaimZoneInstanceRow(zoneInstanceID))
            {
                Log.Warning($"HandleServerSpinUpMessage - Not starting Zone Instance {zoneInstanceID}: its row is gone, stale or no longer waiting for a server.");
                return;
            }

            string serverArguments = (_owsInstanceLauncherOptions.Value.IsServerEditor ? "\"" + _owsInstanceLauncherOptions.Value.PathToUProject + "\" " : "")
                + "{0}?listen -server "
                + (_owsInstanceLauncherOptions.Value.UseServerLog ? "-log " : "")
                + (_owsInstanceLauncherOptions.Value.UseNoSteam ? "-nosteam " : "")
                + "-port={1} "
                + "-zoneinstanceid={2}";
            serverArguments = String.Format(serverArguments, mapName, port, zoneInstanceID);

            if (!string.IsNullOrWhiteSpace(_owsInstanceLauncherOptions.Value.OtherCustomFlags))
            {
                serverArguments += " " + ExpandCustomFlags(_owsInstanceLauncherOptions.Value.OtherCustomFlags, zoneInstanceID, port);
            }

            bool started;
            lock (_processLifecycleLock)
            {
                //The lookup or claim may have been answered after disposal stopped the tracked servers. Nothing would stop one
                //started now. The row is left alone: Instance Management removes this launcher's rows when it shuts down.
                if (_disposed)
                {
                    Log.Warning($"HandleServerSpinUpMessage - Not starting Zone Instance {zoneInstanceID}: this launcher is shutting down.");
                    return;
                }

                started = TryStartZoneServer(customerGUID, worldServerID, zoneInstanceID, mapName, port, serverArguments);
            }

            if (!started)
            {
                await CleanUpFailedSpinUp(zoneInstanceID, "start failure");
            }
        }

        //Call with _processLifecycleLock held. False means the process could not be started.
        private bool TryStartZoneServer(Guid customerGUID, int worldServerID, int zoneInstanceID, string mapName, int port, string serverArguments)
        {
            System.Diagnostics.Process proc = new System.Diagnostics.Process
            {
                StartInfo = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = _owsInstanceLauncherOptions.Value.PathToDedicatedServer,
                    Arguments = Encoding.Default.GetString(Encoding.UTF8.GetBytes(serverArguments)),
                    UseShellExecute = false,
                    RedirectStandardOutput = false,
                    CreateNoWindow = false
                },
                EnableRaisingEvents = true
            };
            proc.Exited += (_, _) => _ = ReportZoneProcessExited(proc, zoneInstanceID, mapName, port);

            try
            {
                proc.Start();
            }
            catch (Exception ex)
            {
                //For example a wrong PathToDedicatedServer. No process will ever heartbeat for this row, so remove it now.
                Log.Error(ex, $"HandleServerSpinUpMessage - Could not start {_owsInstanceLauncherOptions.Value.PathToDedicatedServer} for Zone Instance {zoneInstanceID}. Aborting spin up.");
                proc.Dispose();
                return false;
            }
            //proc.WaitForInputIdle();

            DateTime? processStartTimeUtc = null;
            long? processStartStamp = null;
            try
            {
                processStartTimeUtc = proc.StartTime.ToUniversalTime();
                processStartStamp = ProcessStartStamp.Read(proc);
            }
            catch
            {
                //These can throw if the process exited immediately. Without a stamp this entry's PID will never be killed.
            }

            string processName = proc.ProcessName;

            _zoneServerProcessesRepository.AddZoneServerProcess(new ZoneServerProcess
            {
                ZoneInstanceId = zoneInstanceID,
                MapName = mapName,
                Port = port,
                ProcessId = proc.Id,
                ProcessName = processName,
                ProcessStartTimeUtc = processStartTimeUtc,
                ProcessStartStamp = processStartStamp
            });

            Log.Information($"{customerGUID} : {worldServerID} : {mapName} : {port} has started.  ProcessId: {proc.Id}, ProcessName: {processName}");

            //An exit before the Add above found nothing to remove, so check once more now the entry is there.
            if (proc.HasExited)
            {
                _zoneServerProcessesRepository.RemoveZoneServerProcess(zoneInstanceID, proc.Id);
            }

            //Readiness (Status = 2) is now reported by the dedicated server itself via UpdateNumberOfPlayers (see AOWSGameMode::StartPlay).
            return true;
        }

        private async Task<bool> SpinUpMatchesZoneInstanceRow(int worldServerID, int zoneInstanceID, string mapName, int port)
        {
            var zoneInstance = await PostSpinUpRequest<GetServerInstanceFromPort>("GetZoneInstanceForSpinUp", "lookup", zoneInstanceID);

            return zoneInstance != null && zoneInstance.MatchesSpinUp(worldServerID, zoneInstanceID, mapName, port);
        }

        //Renews the row for the server about to be started. False means the row can't have a server started for it any more.
        private async Task<bool> ClaimZoneInstanceRow(int zoneInstanceID)
        {
            var claim = await PostSpinUpRequest<SuccessAndErrorMessage>("ClaimZoneInstanceForSpinUp", "claim", zoneInstanceID);

            return claim != null && claim.Success;
        }

        //A failed request throws. SpinUpLookupUnavailableException keeps the command until Instance Management answers again (see
        //ProcessDelivery): an Instance Management restart must not lose a spin-up. Any other failure is retried only once.
        private async Task<T> PostSpinUpRequest<T>(string endpoint, string requestName, int zoneInstanceID)
        {
            var instanceManagementHttpClient = _httpClientFactory.CreateClient("OWSInstanceManagement");

            var zoneInstanceRequest = new StringContent(zoneInstanceID.ToString(), Encoding.UTF8, "application/json");
            HttpResponseMessage responseMessage;
            try
            {
                responseMessage = await instanceManagementHttpClient.PostAsync("api/Instance/" + endpoint, zoneInstanceRequest);
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
            {
                //No response, or HttpClient's own timeout, which it reports as a cancellation.
                throw new SpinUpLookupUnavailableException($"Instance Management did not answer the {requestName} of Zone Instance {zoneInstanceID}.", ex);
            }

            if (responseMessage.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError)
            {
                throw new SpinUpLookupUnavailableException($"Instance Management answered the {requestName} of Zone Instance {zoneInstanceID} with HTTP {(int)responseMessage.StatusCode}.");
            }

            responseMessage.EnsureSuccessStatusCode();

            string responseContentString = await responseMessage.Content.ReadAsStringAsync();
            return JsonSerializer.Deserialize<T>(responseContentString, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            });
        }

        //Marks a zone instance that never got a running server as shutting down and removes its row.
        private async Task CleanUpFailedSpinUp(int zoneInstanceID, string reason)
        {
            try
            {
                await SetZoneInstanceStatus(zoneInstanceID, 3);
                await CompleteZoneInstanceShutdownRequest(zoneInstanceID);
            }
            catch (Exception ex)
            {
                Log.Error($"HandleServerSpinUpMessage - Failed to clean up broken Zone Instance {zoneInstanceID} after {reason}: {ex.Message}");
            }
        }

        public async Task HandleServerShutDownMessage(Guid customerGUID, int zoneInstanceID)
        {
            Log.Information($"Shutting down {customerGUID} : {zoneInstanceID}");

            //Security Check on CustomerGUID
            if (_customerGUID != customerGUID)
            {
                Log.Error("HandleServerShutDownMessage - Incoming CustomerGUID does not match OWSAPIKey in appsettings.json");
                return;
            }

            ZoneServerProcess tracked = _zoneServerProcessesRepository.GetZoneServerProcesses().Find(process => process.ZoneInstanceId == zoneInstanceID);

            bool completeShutdown = true;

            if (tracked != null && tracked.ProcessId > 0)
            {
                //A PID that can't be shown to be the zone server's is left alone, and there is nothing more to wait for.
                completeShutdown = TrackedZoneProcess.Stop(tracked) != TrackedZoneProcessStopResult.StillRunning;
            }
            else
            {
                Log.Warning($"HandleServerShutDownMessage - No tracked process found for Zone Instance {zoneInstanceID}. Completing shutdown cleanup.");
            }

            if (completeShutdown)
            {
                try
                {
                    if (await CompleteZoneInstanceShutdownRequest(zoneInstanceID))
                    {
                        _zoneServerProcessesRepository.RemoveZoneServerProcess(zoneInstanceID);
                    }
                }
                catch (Exception ex)
                {
                    Log.Error($"HandleServerShutDownMessage - Error completing shutdown cleanup for Zone Instance {zoneInstanceID}: {ex.Message}");
                }
            }
            else
            {
                //The row stays at status 3, which stops its heartbeat, so health monitoring sees it go stale and
                //requests the shutdown again.
                Log.Error($"HandleServerShutDownMessage - Zone Instance {zoneInstanceID} process did not exit. Shutdown cleanup was skipped.");
            }
        }

        public void ShutDownAllZoneServerInstances()
        {
            Log.Information("Shutting down all Server Instances...");

            foreach (var zoneServerInstance in _zoneServerProcessesRepository.GetZoneServerProcesses())
            {
                if (zoneServerInstance.ProcessId <= 0)
                {
                    continue;
                }

                //One entry that can't be stopped must not leave the servers after it running.
                try
                {
                    if (TrackedZoneProcess.Stop(zoneServerInstance) == TrackedZoneProcessStopResult.StillRunning)
                    {
                        Log.Error($"ShutDownAllZoneServerInstances - Zone Instance {zoneServerInstance.ZoneInstanceId} process {zoneServerInstance.ProcessId} did not exit.");
                    }
                }
                catch (Exception ex)
                {
                    Log.Error(ex, $"ShutDownAllZoneServerInstances - Could not stop Zone Instance {zoneServerInstance.ZoneInstanceId} process {zoneServerInstance.ProcessId}.");
                }
            }
        }

        private void RegisterInstanceLauncherRequest()
        {
            Log.Information("Registering launcher {LauncherGuid} in region {ServerRegion}.",
                _launcherGUID, String.IsNullOrWhiteSpace(_ServerRegion) ? "(default)" : _ServerRegion);
            using var client = _httpClientFactory.CreateClient("OWSInstanceManagement");

            var payload = new
            {
                request = new RegisterInstanceLauncherRequestPayload
                {
                    launcherGUID = _launcherGUID.ToString(),
                    ServerIP = _serverIP,
                    MaxNumberOfInstances = _MaxNumberOfInstances,
                    InternalServerIP = _InternalServerIP,
                    StartingInstancePort = _StartingInstancePort,
                    ServerRegion = _ServerRegion
                }
            };

            using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
            using var response = client.PostAsync("api/Instance/RegisterLauncher", content).GetAwaiter().GetResult();
            response.EnsureSuccessStatusCode();
            string body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            var result = JsonSerializer.Deserialize<SuccessAndErrorMessage>(body,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (result?.Success != true)
            {
                throw new InvalidOperationException("Instance Management did not acknowledge launcher registration.");
            }

            Log.Information("Registered launcher {LauncherGuid}.", _launcherGUID);
        }

        private int StartInstanceLauncherRequest()
        {
            using var client = _httpClientFactory.CreateClient("OWSInstanceManagement");
            using var request = new HttpRequestMessage(HttpMethod.Get, "api/Instance/StartInstanceLauncher");
            request.Headers.Add("X-LauncherGUID", _launcherGUID.ToString());
            using var response = client.SendAsync(request).GetAwaiter().GetResult();
            response.EnsureSuccessStatusCode();
            string body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            if (!Int32.TryParse(body, out int worldServerId) || worldServerId < 1)
            {
                throw new InvalidOperationException("Instance Management did not return a valid World Server ID when starting the launcher.");
            }

            return worldServerId;
        }

        private async Task ShutDownInstanceLauncherRequest(int worldServerId)
        {
            using var instanceManagementHttpClient = _httpClientFactory.CreateClient("OWSInstanceManagement");

            var worldServerIDRequestPayload = new
            {
                request = new WorldServerIDRequestPayload
                {
                    WorldServerID = worldServerId
                }
            };

            var shutDownInstanceLauncherRequest = new StringContent(JsonSerializer.Serialize(worldServerIDRequestPayload), Encoding.UTF8, "application/json");

            using var request = new HttpRequestMessage()
            {
                RequestUri = new Uri(instanceManagementHttpClient.BaseAddress + "api/Instance/ShutDownInstanceLauncher"),
                Method = HttpMethod.Post,
                Content = shutDownInstanceLauncherRequest
            };
            request.Headers.Add("X-LauncherGUID", _launcherGUID.ToString());

            using var responseMessage = await instanceManagementHttpClient.SendAsync(request);
            responseMessage.EnsureSuccessStatusCode();
        }

        private async Task SetZoneInstanceStatus(int zoneInstanceID, int instanceStatus)
        {
            using var instanceManagementHttpClient = _httpClientFactory.CreateClient("OWSInstanceManagement");

            var setZoneInstanceStatusRequestPayload = new
            {
                request = new SetZoneInstanceStatusRequestPayload
                {
                    ZoneInstanceID = zoneInstanceID,
                    InstanceStatus = instanceStatus
                }
            };

            using var setZoneInstanceStatusRequest = new StringContent(JsonSerializer.Serialize(setZoneInstanceStatusRequestPayload), Encoding.UTF8, "application/json");
            using var responseMessage = await instanceManagementHttpClient.PostAsync("api/Instance/SetZoneInstanceStatus", setZoneInstanceStatusRequest);
            responseMessage.EnsureSuccessStatusCode();
            var result = await responseMessage.Content.ReadFromJsonAsync<SuccessAndErrorMessage>();
            if (result?.Success != true)
            {
                throw new InvalidOperationException($"Instance Management did not acknowledge status {instanceStatus} for Zone Instance {zoneInstanceID}. {result?.ErrorMessage}");
            }
        }

        // Instance Management decides expected vs unexpected from the instance's row; this only reports the exit code.
        private async Task ReportZoneProcessExited(System.Diagnostics.Process proc, int zoneInstanceID, string mapName, int port)
        {
            //Otherwise the entry outlives the process and its PID can later be handed to an unrelated one. The process ID is
            //part of the match because a new server for this zone instance may already have replaced the entry.
            _zoneServerProcessesRepository.RemoveZoneServerProcess(zoneInstanceID, proc.Id);

            try
            {
                int exitCode = proc.ExitCode;
                Log.Information($"{mapName} : {port} : zone instance {zoneInstanceID} exited with code {exitCode}.");

                var instanceManagementHttpClient = _httpClientFactory.CreateClient("OWSInstanceManagement");

                var zoneProcessExitedRequestPayload = new
                {
                    request = new ZoneProcessExitedRequestPayload
                    {
                        ZoneInstanceID = zoneInstanceID,
                        ExitCode = exitCode,
                        MapName = mapName,
                        Port = port
                    }
                };

                var zoneProcessExitedRequest = new StringContent(JsonSerializer.Serialize(zoneProcessExitedRequestPayload), Encoding.UTF8, "application/json");

                var responseMessage = await instanceManagementHttpClient.PostAsync("api/Instance/ZoneProcessExited", zoneProcessExitedRequest);
                if (!responseMessage.IsSuccessStatusCode)
                {
                    Log.Warning($"ZoneProcessExited for zone instance {zoneInstanceID} returned HTTP {(int)responseMessage.StatusCode}.");
                }
            }
            catch (Exception ex)
            {
                Log.Warning(ex, $"Could not report the exit of zone instance {zoneInstanceID}.");
            }
        }

        //Returns true if a UDP socket can bind the port (i.e. it is free). Used to avoid starting a server on a port a
        //leaked/lingering zone server still holds.
        private static bool IsUdpPortAvailable(int port)
        {
            try
            {
                using (var udpClient = new System.Net.Sockets.UdpClient(port))
                {
                    return true;
                }
            }
            catch (System.Net.Sockets.SocketException)
            {
                return false;
            }
        }

        private async Task<bool> CompleteZoneInstanceShutdownRequest(int zoneInstanceID)
        {
            var instanceManagementHttpClient = _httpClientFactory.CreateClient("OWSInstanceManagement");

            var zoneInstanceIDRequestPayload = new ZoneInstanceIDRequestPayload
            {
                ZoneInstanceID = zoneInstanceID
            };

            for (int attempt = 1; attempt <= CompleteZoneInstanceShutdownAttempts; attempt++)
            {
                var completeZoneInstanceShutdownRequest = new StringContent(JsonSerializer.Serialize(zoneInstanceIDRequestPayload), Encoding.UTF8, "application/json");
                var responseMessage = await instanceManagementHttpClient.PostAsync("api/Instance/CompleteZoneInstanceShutdown", completeZoneInstanceShutdownRequest);

                if (!responseMessage.IsSuccessStatusCode)
                {
                    Log.Error($"CompleteZoneInstanceShutdownRequest failed for Zone Instance {zoneInstanceID}. HTTP Status: {responseMessage.StatusCode}");
                    return false;
                }

                string responseContentString = await responseMessage.Content.ReadAsStringAsync();
                var output = JsonSerializer.Deserialize<SuccessAndErrorMessage>(responseContentString, new JsonSerializerOptions
                {
                    PropertyNameCaseInsensitive = true
                });

                if (output != null && output.Success)
                {
                    return true;
                }

                if (output?.ErrorMessage?.Contains("is not shutting down", StringComparison.OrdinalIgnoreCase) == true
                    && attempt < CompleteZoneInstanceShutdownAttempts)
                {
                    Log.Warning($"CompleteZoneInstanceShutdownRequest retrying for Zone Instance {zoneInstanceID}. Error: {output.ErrorMessage}");
                    await Task.Delay(CompleteZoneInstanceShutdownRetryDelay);
                    continue;
                }

                Log.Error($"CompleteZoneInstanceShutdownRequest failed for Zone Instance {zoneInstanceID}. Error: {output?.ErrorMessage}");
                return false;
            }

            return false;
        }

        private void WatchConsumer(AsyncEventingBasicConsumer consumer, string queue)
        {
            var owner = connection;
            //RabbitMQ.Client 6.8.1 also raises ConsumerCancelled on channel shutdown.
            consumer.ConsumerCancelled += (_, _) =>
            {
                lock (_readinessLock)
                {
                    //Ignore callbacks from retired consumers and leave connection drops to automatic recovery; DoWork pauses heartbeats meanwhile.
                    if (_consumerConnection != owner || !owner.IsOpen)
                    {
                        return Task.CompletedTask;
                    }

                    _consumerConnection = null;
                    _owsInstanceLauncherDataRepository.SetWorldServerID(0);
                }
                Log.Warning("RabbitMQ consumer for {Queue} stopped. Pausing launcher heartbeats until both consumers restart.", queue);
                return Task.CompletedTask;
            };
        }

        private static void RunShutDownStep(string description, Action step)
        {
            try
            {
                step();
            }
            catch (Exception ex)
            {
                Log.Error(ex, $"Error {description}.");
            }
        }

        public void Dispose()
        {
            lock (_startupLock)
            {
                if (_disposed)
                {
                    return;
                }

                //A spin-up that got the lock first is already tracked, so it is stopped below; any later one is refused.
                lock (_processLifecycleLock)
                {
                    _disposed = true;
                }

                lock (_readinessLock)
                {
                    _consumerConnection = null;
                    _owsInstanceLauncherDataRepository.SetWorldServerID(0);
                }
            }

            Log.Information("Shutting Down OWS Instance Launcher...");

            //Ends a spin-up's wait before its next lookup, so nothing is requeued to this launcher while it shuts down.
            _stopping.Cancel();

            if (_worldServerId > 0)
            {
                //The zone servers must still be stopped when Instance Management can't be reached.
                RunShutDownStep("telling Instance Management the launcher is shutting down", () => ShutDownInstanceLauncherRequest(_worldServerId).Wait());

                RunShutDownStep("stopping the zone servers", ShutDownAllZoneServerInstances);
            }

            if (serverSpinUpChannel != null)
            {
                RunShutDownStep("closing the spin-up channel", serverSpinUpChannel.Close);
            }
            if (serverShutDownChannel != null)
            {
                RunShutDownStep("closing the shut-down channel", serverShutDownChannel.Close);
            }
            if (connection != null)
            {
                RunShutDownStep("closing the RabbitMQ connection", connection.Close);
            }

            Log.Information("Done!");
        }
    }
}
