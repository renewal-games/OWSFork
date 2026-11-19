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
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Serilog;

namespace OWSInstanceLauncher.Services
{
    public class ServerLauncherMQListener : IInstanceLauncherJob //BackgroundService
    {
        private const int CompleteZoneInstanceShutdownAttempts = 5;
        private static readonly TimeSpan CompleteZoneInstanceShutdownRetryDelay = TimeSpan.FromMilliseconds(500);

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
        private readonly int _worldServerId;
        private readonly string _serverIP;
        private readonly int _MaxNumberOfInstances;
        private readonly string _InternalServerIP;
        private readonly int _StartingInstancePort;
        private readonly string _ServerRegion;

        private readonly IConnectionFactory _connectionFactory;
        //Held while connecting and starting the consumers, so two DoWork calls can never both register consumers.
        private readonly object _consumerSetupLock = new object();
        private bool _consumersStarted;

        public ServerLauncherMQListener(IWritableOptions<OWSInstanceLauncherOptions> owsInstanceLauncherOptions, IOptions<APIPathOptions> owsAPIPathOptions, IOptions<RabbitMQOptions> rabbitMQOptions, IHttpClientFactory httpClientFactory, IZoneServerProcessesRepository zoneServerProcessesRepository,
            IOWSInstanceLauncherDataRepository owsInstanceLauncherDataRepository)
            : this(owsInstanceLauncherOptions, owsAPIPathOptions, httpClientFactory, zoneServerProcessesRepository, owsInstanceLauncherDataRepository,
                  CreateConnectionFactory(rabbitMQOptions.Value))
        {
        }

        //Not public: SimpleInjector builds the listener through the single public constructor. Tests pass a fake broker here.
        internal ServerLauncherMQListener(IWritableOptions<OWSInstanceLauncherOptions> owsInstanceLauncherOptions, IOptions<APIPathOptions> owsAPIPathOptions, IHttpClientFactory httpClientFactory, IZoneServerProcessesRepository zoneServerProcessesRepository,
            IOWSInstanceLauncherDataRepository owsInstanceLauncherDataRepository, IConnectionFactory connectionFactory)
        {
            _connectionFactory = connectionFactory;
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

            RegisterLauncher();

            _worldServerId = GetWorldServerID();

            //RabbitMQ is connected from DoWork, not here: DoWork is retried until it succeeds, so a broker that is down
            //when the launcher starts is picked up once it is back instead of leaving the launcher deaf until a restart.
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

        public void RegisterLauncher()
        {
            //The region is logged because it decides which players this host can ever receive: a blank or
            //misspelled value registers the host in the default region and silently strands the other one.
            Log.Information($"Attempting to register Launcher GUID: {_launcherGUID} in region: {(String.IsNullOrWhiteSpace(_ServerRegion) ? "(default)" : _ServerRegion)}");
            var isregistered = RegisterInstanceLauncherRequest();

            if (isregistered == 1)
            {
                Log.Information($"Success!  Registered: {_launcherGUID}");
            }
            else
            {
                Log.Error($"Error Registering: {_launcherGUID}");
            }
        }

        /*
        private Guid GetLauncherGuid()
        {
            return Guid.Parse(File.ReadAllText("Guid.txt"));
        }
        */

        private int GetWorldServerID()
        {
            int worldServerID = _owsInstanceLauncherDataRepository.GetWorldServerID();

            if (worldServerID < 1)
            {
                worldServerID = StartInstanceLauncherRequest();
                _owsInstanceLauncherDataRepository.SetWorldServerID(worldServerID);
            }

            return worldServerID;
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


            connection.ConnectionShutdown += RabbitMQ_ConnectionShutdown;
        }

        //Run by TimedHostedService, which calls it again every 10 seconds until a call returns without throwing. So a failed
        //connect throws: the launcher keeps trying until RabbitMQ is reachable. Once connected, RabbitMQ.Client's automatic
        //recovery restores the connection, channels and consumers after a later drop, so this only has to succeed once.
        //protected override Task ExecuteAsync(CancellationToken stoppingToken)
        public void DoWork()
        {
            //This will be null if there was a problem with initialization in the constructor
            if (_owsInstanceLauncherOptions == null)
            {
                return;
            }

            //A connect can take longer than the timer interval, so the next call may arrive while one is still running. It
            //must throw rather than return: returning counts as success and stops the retries.
            if (!Monitor.TryEnter(_consumerSetupLock))
            {
                throw new InvalidOperationException("Still connecting to RabbitMQ.");
            }

            try
            {
                if (_consumersStarted)
                {
                    return;
                }

                try
                {
                    InitRabbitMQ();
                    StartConsumers();
                }
                catch (Exception ex)
                {
                    Log.Error($"Error connecting to RabbitMQ. This launcher receives no spin-up or shut-down commands until it connects; it will keep retrying.  Check that your can access RabbitMQ from your browser by going to: http://host.docker.internal:15672/  Use default username / password: dev / test.  If the page doesn't load check your Windows HOSTs file for the three entries that Docker Desktop is supposed to add on installation.  If the page does load, but you can't login, you probably have another copy of RabbitMQ already running.  Disable your copy of RabbitMQ and try again.  Error message: {ex.Message}");
                    //Start the next attempt from nothing, so a half-finished one can't leave a consumer behind to be doubled.
                    CloseRabbitMQ();
                    throw;
                }

                _consumersStarted = true;
                Log.Information("Registered OWS Instance Launcher with RabbitMQ ServerSpinUp Queue Success!");
            }
            finally
            {
                Monitor.Exit(_consumerSetupLock);
            }
        }

        private void CloseRabbitMQ()
        {
            if (connection != null)
            {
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

            serverSpinUpConsumer.Received += (model, ea) => ProcessDelivery(serverSpinUpChannel, ea, "spin-up", async () =>
            {
                MQSpinUpServerMessage serverSpinUpMessage = MQSpinUpServerMessage.Deserialize(ea.Body.ToArray());
                Log.Information($"Server Spin Up Message Received: {serverSpinUpMessage.CustomerGUID} WorldServerID: {serverSpinUpMessage.WorldServerID} ZoneInstanceID: {serverSpinUpMessage.ZoneInstanceID} MapName: {serverSpinUpMessage.MapName} Port: {serverSpinUpMessage.Port} Redelivered: {ea.Redelivered}");
                await HandleServerSpinUpMessage(
                    serverSpinUpMessage.CustomerGUID,
                    serverSpinUpMessage.WorldServerID,
                    serverSpinUpMessage.ZoneInstanceID,
                    serverSpinUpMessage.MapName,
                    serverSpinUpMessage.Port);
            });

            serverSpinUpConsumer.Shutdown += OnServerSpinUpConsumerShutdown;
            serverSpinUpConsumer.Registered += OnServerSpinUpConsumerRegistered;
            serverSpinUpConsumer.Unregistered += OnServerSpinUpConsumerUnregistered;
            serverSpinUpConsumer.ConsumerCancelled += OnServerSpinUpConsumerConsumerCancelled;

            //Manual ack: a command is only removed from the queue once it has been handled (see ProcessDelivery).
            serverSpinUpChannel.BasicConsume(queue: serverSpinUpQueueName,
                                         autoAck: false,
                                         consumer: serverSpinUpConsumer);

            //Server Shut Down
            var serverShutDownConsumer = new AsyncEventingBasicConsumer(serverShutDownChannel);

            serverShutDownConsumer.Received += (model, ea) => ProcessDelivery(serverShutDownChannel, ea, "shut-down", async () =>
            {
                MQShutDownServerMessage serverShutDownMessage = MQShutDownServerMessage.Deserialize(ea.Body.ToArray());
                Log.Information($"Server Shut Down Message Received: {serverShutDownMessage.CustomerGUID} ZoneInstanceID: {serverShutDownMessage.ZoneInstanceID} Redelivered: {ea.Redelivered}");
                await HandleServerShutDownMessage(
                    serverShutDownMessage.CustomerGUID,
                    serverShutDownMessage.ZoneInstanceID
                );
            });

            serverShutDownConsumer.Shutdown += OnServerShutDownConsumerShutdown;
            serverShutDownConsumer.Registered += OnServerShutDownConsumerRegistered;
            serverShutDownConsumer.Unregistered += OnServerShutDownConsumerUnregistered;
            serverShutDownConsumer.ConsumerCancelled += OnServerShutDownConsumerConsumerCancelled;

            serverShutDownChannel.BasicConsume(queue: serverShutDownQueueName,
                                         autoAck: false,
                                         consumer: serverShutDownConsumer);
        }

        //Acks a command only after its handler finished, so a launcher that dies mid-handling leaves it in the queue to be
        //delivered again. A handler that throws is requeued once; if the redelivery throws too it is dropped, so one bad
        //command cannot loop forever. Handlers deal with their own expected failures (port conflict, bad path) and
        //return normally, which acks: retrying those would not help.
        public static async Task ProcessDelivery(IModel channel, BasicDeliverEventArgs ea, string commandName, Func<Task> handle)
        {
            try
            {
                await handle();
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
                await CleanUpFailedSpinUp(zoneInstanceID, "start failure");
                return;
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
        }

        //A failed lookup throws, so the command is requeued once: an Instance Management restart must not lose a spin-up.
        private async Task<bool> SpinUpMatchesZoneInstanceRow(int worldServerID, int zoneInstanceID, string mapName, int port)
        {
            var instanceManagementHttpClient = _httpClientFactory.CreateClient("OWSInstanceManagement");

            var zoneInstanceRequest = new StringContent(zoneInstanceID.ToString(), Encoding.UTF8, "application/json");
            var responseMessage = await instanceManagementHttpClient.PostAsync("api/Instance/GetZoneInstanceForSpinUp", zoneInstanceRequest);
            responseMessage.EnsureSuccessStatusCode();

            string responseContentString = await responseMessage.Content.ReadAsStringAsync();
            var zoneInstance = JsonSerializer.Deserialize<GetServerInstanceFromPort>(responseContentString, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            });

            return zoneInstance != null && zoneInstance.MatchesSpinUp(worldServerID, zoneInstanceID, mapName, port);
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

            //Lookup failures must reach ProcessDelivery's retry handling before any process is stopped.
            var client = _httpClientFactory.CreateClient("OWSInstanceManagement");
            using var request = new StringContent(zoneInstanceID.ToString(), Encoding.UTF8, "application/json");
            using var response = await client.PostAsync("api/Instance/GetZoneInstance", request);
            response.EnsureSuccessStatusCode();
            var zoneInstance = JsonSerializer.Deserialize<GetServerInstanceFromPort>(await response.Content.ReadAsStringAsync(),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (zoneInstance == null || zoneInstance.MapInstanceID != zoneInstanceID || zoneInstance.Status != 3)
            {
                Log.Warning($"HandleServerShutDownMessage - Skipping Zone Instance {zoneInstanceID}: its current row is missing or is not shutting down.");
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

        private int RegisterInstanceLauncherRequest()
        {
            try
            {
                var instanceManagementHttpClient = _httpClientFactory.CreateClient("OWSInstanceManagement");

                var RegisterLauncherPayload = new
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

                var RegisterLauncherPayloadRequest = new StringContent(JsonSerializer.Serialize(RegisterLauncherPayload), Encoding.UTF8, "application/json");

                var responseMessageAsync = instanceManagementHttpClient.PostAsync("api/Instance/RegisterLauncher", RegisterLauncherPayloadRequest);
                var responseMessage = responseMessageAsync.Result;
                var responseContentAsync = responseMessage.Content.ReadAsStringAsync();

                if (responseMessage == null)
                {
                    return -1;
                }

                if (!responseMessage.IsSuccessStatusCode)
                {
                    return -1;
                }

                return 1;
            }

            catch (Exception ex)
            {
                Log.Error($"Error connecting to Instance Management API: {ex.Message} - {ex.InnerException}");
            }

            return -1;
        }

        private int StartInstanceLauncherRequest()
        {
            try
            {
                var instanceManagementHttpClient = _httpClientFactory.CreateClient("OWSInstanceManagement");

                var request = new HttpRequestMessage()
                {
                    RequestUri = new Uri(instanceManagementHttpClient.BaseAddress + "api/Instance/StartInstanceLauncher"),
                    Method = HttpMethod.Get
                };
                request.Headers.Add("X-LauncherGUID", _launcherGUID.ToString());
                var responseMessageAsync = instanceManagementHttpClient.SendAsync(request);
                var responseMessage = responseMessageAsync.Result;

                if (responseMessage == null)
                {
                    return -1;
                }

                if (!responseMessage.IsSuccessStatusCode)
                {
                    return -1;
                }

                var responseContentAsync = responseMessage.Content.ReadAsStringAsync();
                string responseContentString = responseContentAsync.Result;

                int worldServerID = -1;
                if (Int32.TryParse(responseContentString, out worldServerID))
                {
                    return worldServerID;
                }
            }
            catch (Exception ex)
            {
                Log.Error($"Error connecting to Instance Management API: {ex.Message} - {ex.InnerException}");
            }

            return -1;
        }

        private async Task ShutDownInstanceLauncherRequest(int worldServerId)
        {
            var instanceManagementHttpClient = _httpClientFactory.CreateClient("OWSInstanceManagement");

            var worldServerIDRequestPayload = new
            {
                request = new WorldServerIDRequestPayload
                {
                    WorldServerID = worldServerId
                }
            };

            var shutDownInstanceLauncherRequest = new StringContent(JsonSerializer.Serialize(worldServerIDRequestPayload), Encoding.UTF8, "application/json");

            var request = new HttpRequestMessage()
            {
                RequestUri = new Uri(instanceManagementHttpClient.BaseAddress + "api/Instance/ShutDownInstanceLauncher"),
                Method = HttpMethod.Post,
                Content = shutDownInstanceLauncherRequest
            };
            request.Headers.Add("X-LauncherGUID", _launcherGUID.ToString());

            var responseMessage = await instanceManagementHttpClient.SendAsync(request);

            return;
        }

        private async Task SetZoneInstanceStatus(int zoneInstanceID, int instanceStatus)
        {
            var instanceManagementHttpClient = _httpClientFactory.CreateClient("OWSInstanceManagement");

            var setZoneInstanceStatusRequestPayload = new
            {
                request = new SetZoneInstanceStatusRequestPayload
                {
                    ZoneInstanceID = zoneInstanceID,
                    InstanceStatus = instanceStatus
                }
            };

            var setZoneInstanceStatusRequest = new StringContent(JsonSerializer.Serialize(setZoneInstanceStatusRequestPayload), Encoding.UTF8, "application/json");

            var responseMessage = await instanceManagementHttpClient.PostAsync("api/Instance/SetZoneInstanceStatus", setZoneInstanceStatusRequest);

            return;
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

        private Task OnServerSpinUpConsumerConsumerCancelled(object sender, ConsumerEventArgs e) { return Task.CompletedTask; }
        private Task OnServerSpinUpConsumerUnregistered(object sender, ConsumerEventArgs e) { return Task.CompletedTask; }
        private Task OnServerSpinUpConsumerRegistered(object sender, ConsumerEventArgs e) { return Task.CompletedTask; }
        private Task OnServerSpinUpConsumerShutdown(object sender, ShutdownEventArgs e) { return Task.CompletedTask; }

        private Task OnServerShutDownConsumerConsumerCancelled(object sender, ConsumerEventArgs e) { return Task.CompletedTask; }
        private Task OnServerShutDownConsumerUnregistered(object sender, ConsumerEventArgs e) { return Task.CompletedTask; }
        private Task OnServerShutDownConsumerRegistered(object sender, ConsumerEventArgs e) { return Task.CompletedTask; }
        private Task OnServerShutDownConsumerShutdown(object sender, ShutdownEventArgs e) { return Task.CompletedTask; }


        private void RabbitMQ_ConnectionShutdown(object sender, ShutdownEventArgs e) { }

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
            Log.Information("Shutting Down OWS Instance Launcher...");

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
