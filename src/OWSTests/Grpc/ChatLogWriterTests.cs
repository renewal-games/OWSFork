using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
using ChatServiceApp.Protos;
using Dapper;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using OWSChat.Service;
using OWSData.Models.Composites;
using OWSData.Models.StoredProcs;
using OWSData.Repositories.Interfaces;
using OWSShared.Grpc;
using OWSShared.Middleware;
using OWSTests.Database;
using OWSTests.Party;
using Xunit;

namespace OWSTests.Grpc
{
    /// <summary>
    /// The chat log is the moderation record, so a restart of OWSChat or a dropped database connection must not lose
    /// lines that players already saw.
    /// </summary>
    [Collection(SessionAuthEnvironmentCollection.Name)]
    public class ChatLogWriterTests
    {
        // Docker's default time between SIGTERM and SIGKILL.
        private static readonly TimeSpan DockerStopWindow = TimeSpan.FromSeconds(10);

        [Fact]
        public async Task StoppingRightAfterALine_StoresIt()
        {
            var repository = new RecordingRepository();

            await EnqueueAndStop(repository, "last words");

            Assert.Equal(new[] { "last words" }, repository.Stored);
        }

        public static TheoryData<string> TransientFailures => new() { "connection", "server shutting down", "host lookup" };

        [Theory]
        [MemberData(nameof(TransientFailures))]
        public async Task TransientFailure_IsRetried_AndStoresTheLineOnce(string failure)
        {
            var repository = new RecordingRepository(attempt => attempt > 1 ? null : failure switch
            {
                "connection" => new NpgsqlException("Failed to connect", new SocketException((int)SocketError.ConnectionRefused)),
                "server shutting down" => Postgres(PostgresErrorCodes.AdminShutdown),
                _ => new SocketException((int)SocketError.HostNotFound)
            });

            await EnqueueAndStop(repository, "during the blip");

            Assert.Equal(new[] { "during the blip" }, repository.Stored);
            Assert.Equal(2, repository.Attempts);
        }

        [Fact]
        public async Task TransientFailure_IsRetriedWhileRunning()
        {
            var repository = new RecordingRepository(attempt => attempt == 1 ? Postgres(PostgresErrorCodes.CannotConnectNow) : null);
            var writer = new ChatLogWriter(repository);
            using IHost host = await StartHost(writer);

            writer.Enqueue(Line("during the blip"));

            await repository.FirstStore.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(new[] { "during the blip" }, repository.Stored);
            await host.StopAsync();
            Assert.Equal(2, repository.Attempts);
        }

        [Fact]
        public async Task DataError_IsNotRetried_AndTheNextBatchIsStored()
        {
            var repository = new RecordingRepository(attempt =>
                attempt == 1 ? Postgres(PostgresErrorCodes.CharacterNotInRepertoire) : null);

            await EnqueueAndStop(repository, TwoBatches());

            Assert.Equal(new[] { "second batch" }, repository.Stored);
            Assert.Equal(2, repository.Attempts);
        }

        [Fact]
        public async Task LastingFailure_DropsTheBatchAfterTwoRetries_AndTheNextBatchIsStored()
        {
            var repository = new RecordingRepository(attempt =>
                attempt <= 3 ? Postgres(PostgresErrorCodes.CannotConnectNow) : null);

            await EnqueueAndStop(repository, TwoBatches());

            Assert.Equal(new[] { "second batch" }, repository.Stored);
            Assert.Equal(4, repository.Attempts);
        }

        [Fact]
        public async Task DatabaseThatNeverAnswers_DoesNotHoldUpTheStop()
        {
            var repository = new RecordingRepository { Hangs = true };
            var stopwatch = Stopwatch.StartNew();

            await EnqueueAndStop(repository, "unwritten");

            Assert.True(stopwatch.Elapsed < DockerStopWindow, $"Stopping took {stopwatch.Elapsed}.");
            Assert.Equal(1, repository.Attempts);
        }

        // Kestrel stops first and waits for open streams, so with a player connected it takes the host's whole shutdown
        // timeout. The drain has to come after that and still end before Docker kills the container.
        [Fact]
        public async Task StoppingWithAPlayerConnected_StoresTheirLastLines_InsideDockersStopWindow()
        {
            string previousAuth = Environment.GetEnvironmentVariable(GrpcSessionAuth.RequireSessionAuthVariable);
            Environment.SetEnvironmentVariable(GrpcSessionAuth.RequireSessionAuthVariable, "true");
            try
            {
                var repository = new RecordingRepository();
                IUsersRepository users = FakeRepository.Create<IUsersRepository>((_, _) =>
                    Task.FromResult(new GetUserSession { SelectedCharacterName = "A", UserGuid = Guid.NewGuid() }));

                // The same kind of builder as Program.cs: it decides that Kestrel stops before the other services.
                WebApplicationBuilder builder = WebApplication.CreateBuilder();
                builder.WebHost.ConfigureKestrel(options =>
                    options.Listen(IPAddress.Loopback, 0, listen => listen.Protocols = HttpProtocols.Http2));
                builder.Services.AddGrpc().AddServiceOptions<ChatService>(ChatService.ConfigureGrpc);
                builder.Services.AddSingleton<IChatLogRepository>(repository);
                builder.Services.AddSingleton<ChatLogWriter>();
                builder.Services.AddHostedService(services => services.GetRequiredService<ChatLogWriter>());
                builder.Services.AddSingleton(services =>
                    new ChatService(users, ChatBanTests.NoSanctions(), services.GetRequiredService<ChatLogWriter>(), null));
                builder.Services.Configure<HostOptions>(ChatLogWriter.ConfigureShutdown);
                await using WebApplication app = builder.Build();
                app.MapGrpcService<ChatService>();
                await app.StartAsync();

                using GrpcChannel channel = GrpcChannel.ForAddress(app.Urls.Single());
                using AsyncDuplexStreamingCall<ClientMessage, ServerMessage> call = channel.CreateCallInvoker()
                    .AsyncDuplexStreamingCall(ChatMethod, null, new CallOptions(new Metadata
                    {
                        { GrpcSessionAuth.CustomerGuidHeader, Guid.NewGuid().ToString() },
                        { GrpcSessionAuth.UserSessionGuidHeader, Guid.NewGuid().ToString() }
                    }));
                await call.RequestStream.WriteAsync(new ClientMessage { PlayerName = "A" });
                await Say("before the stop");

                var stopwatch = Stopwatch.StartNew();
                Task stop = app.StopAsync();
                await Say("while stopping");
                await stop.WaitAsync(TimeSpan.FromSeconds(60));

                Assert.Equal(new[] { "before the stop", "while stopping" }, repository.Stored);
                Assert.True(stopwatch.Elapsed < DockerStopWindow, $"Stopping took {stopwatch.Elapsed}.");

                async Task Say(string text)
                {
                    await call.RequestStream.WriteAsync(new ClientMessage
                    {
                        MesssageType = ChatType.MessageTypeGeneral,
                        Chat = new ClientMessageChat { Text = text }
                    });
                    Assert.True(await call.ResponseStream.MoveNext().WaitAsync(TimeSpan.FromSeconds(5)));
                    Assert.Equal(text, call.ResponseStream.Current.Chat.Text);
                }
            }
            finally
            {
                Environment.SetEnvironmentVariable(GrpcSessionAuth.RequireSessionAuthVariable, previousAuth);
            }
        }

        private static readonly Method<ClientMessage, ServerMessage> ChatMethod = new(
            MethodType.DuplexStreaming,
            "Chat.ChatApp",
            "Chat",
            Marshallers.Create(m => m.ToByteArray(), ClientMessage.Parser.ParseFrom),
            Marshallers.Create(m => m.ToByteArray(), ServerMessage.Parser.ParseFrom));

        private static async Task EnqueueAndStop(RecordingRepository repository, params string[] messages)
        {
            var writer = new ChatLogWriter(repository);
            using IHost host = await StartHost(writer);
            foreach (string message in messages)
            {
                writer.Enqueue(Line(message));
            }

            await host.StopAsync();
        }

        private static async Task<IHost> StartHost(ChatLogWriter writer)
        {
            IHost host = new HostBuilder()
                .ConfigureServices(services => services.AddHostedService(_ => writer).Configure<HostOptions>(ChatLogWriter.ConfigureShutdown))
                .Build();
            await host.StartAsync();
            return host;
        }

        // The writer takes at most 500 lines per batch.
        private static string[] TwoBatches() => Enumerable.Repeat("first batch", 500).Append("second batch").ToArray();

        private static PostgresException Postgres(string sqlState) => new("test failure", "ERROR", "ERROR", sqlState);

        internal static ChatLogEntry Line(string message) => new()
        {
            CustomerGUID = Guid.NewGuid(),
            CreateDate = DateTime.UtcNow,
            Channel = "general",
            SenderName = "A",
            Message = message
        };

        /// <summary>Keeps what it stored; <paramref name="failure"/> gives the exception for an attempt, or null.</summary>
        private sealed class RecordingRepository(Func<int, Exception> failure = null) : IChatLogRepository
        {
            private readonly List<string> _stored = new();
            private readonly TaskCompletionSource _firstStore = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private int _attempts;

            public bool Hangs { get; init; }
            public Task FirstStore => _firstStore.Task;

            public int Attempts
            {
                get { lock (_stored) return _attempts; }
            }

            public IReadOnlyList<string> Stored
            {
                get { lock (_stored) return _stored.ToArray(); }
            }

            public async Task AddBatch(IReadOnlyCollection<ChatLogEntry> entries)
            {
                await Task.Yield();
                lock (_stored)
                {
                    _attempts++;
                    if (failure?.Invoke(_attempts) is Exception ex)
                        throw ex;
                    if (!Hangs)
                        _stored.AddRange(entries.Select(e => e.Message));
                }

                if (Hangs)
                    await new TaskCompletionSource().Task;
                _firstStore.TrySetResult();
            }

            public Task<IEnumerable<ChatLogEntry>> Search(Guid customerGUID, string sender, string text, long beforeID, int limit) =>
                throw new NotSupportedException();
        }
    }

    /// <summary>Runs OWSChat's own Program against Postgres, so its registrations are covered too.</summary>
    [Collection(SessionAuthEnvironmentCollection.Name)]
    public class ChatLogShutdownTests : IClassFixture<PostgresTestDatabases>
    {
        private readonly PostgresTestDatabases _databases;
        public ChatLogShutdownTests(PostgresTestDatabases databases) => _databases = databases;

        [PostgresFact]
        public async Task StoppingOWSChatRightAfterALine_StoresIt()
        {
            string connectionString = _databases.ConnectionString(SchemaSource.Migrated);
            string[] previousPrefixes = StoreCustomerGUIDMiddleware.ProtectedPathPrefixes;
            ChatLogEntry line = ChatLogWriterTests.Line("last words");
            try
            {
                await using var factory = new WebApplicationFactory<ChatService>();
                await using var chat = factory.WithWebHostBuilder(web => web
                    .UseSetting("OWSStorageConfig:OWSDBBackend", "postgres")
                    .UseSetting("OWSStorageConfig:OWSDBConnectionString", connectionString));
                // The instance ChatService is given, not merely the one the host runs.
                ChatLogWriter writer = chat.Services.GetRequiredService<SimpleInjector.Container>().GetInstance<ChatLogWriter>();

                writer.Enqueue(line);
                await chat.Services.GetRequiredService<IHost>().StopAsync();

                await using var connection = new NpgsqlConnection(connectionString);
                Assert.Equal(new[] { line.Message }, await connection.QueryAsync<string>(
                    "SELECT Message FROM ChatLog WHERE CustomerGUID = @CustomerGUID", new { line.CustomerGUID }));
            }
            finally
            {
                StoreCustomerGUIDMiddleware.ProtectedPathPrefixes = previousPrefixes;
            }
        }
    }
}
