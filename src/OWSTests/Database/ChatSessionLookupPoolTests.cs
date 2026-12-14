using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using ChatServiceApp.Protos;
using Dapper;
using Grpc.Core;
using Npgsql;
using OWSChat.Service;
using OWSData.Models.Composites;
using OWSData.Models.StoredProcs;
using OWSData.Repositories.Implementations.Postgres;
using OWSData.Repositories.Interfaces;
using OWSShared.Grpc;
using OWSShared.Options;
using OWSTests.Grpc;
using Xunit;

namespace OWSTests.Database
{
    /// <summary>
    /// Chat's session lookups share the process's Npgsql pool with everything else chat queries. These run the
    /// lookups through a real five-connection pool, the size the Hetzner profile gives each service
    /// (OWS_DB_MAX_POOL_SIZE=5), so a flood of slow lookups from one address can be seen taking real connections.
    /// </summary>
    [Collection(SessionAuthEnvironmentCollection.Name)]
    public class ChatSessionLookupPoolTests : IClassFixture<PostgresTestDatabases>
    {
        private const int PoolSize = 5;
        private readonly PostgresTestDatabases _databases;

        public ChatSessionLookupPoolTests(PostgresTestDatabases databases)
        {
            _databases = databases;
        }

        [PostgresFact]
        public async Task StalledLookupsFromOneAddress_LeaveAnotherAddressAPooledConnectionToAuthenticate()
        {
            // Its own pool: Npgsql pools by connection string, so the application name keeps other tests out of it.
            string pooled = new NpgsqlConnectionStringBuilder(_databases.ConnectionString(SchemaSource.SetupSql))
            {
                MaxPoolSize = PoolSize,
                ApplicationName = "chat-lookup-pool-" + Guid.NewGuid().ToString("N")
            }.ConnectionString;
            var users = new UsersRepository(Microsoft.Extensions.Options.Options.Create(new StorageOptions
            {
                OWSDBBackend = "postgres",
                OWSDBConnectionString = pooled
            }), Microsoft.Extensions.Logging.Abstractions.NullLogger<UsersRepository>.Instance);

            Guid customer = Guid.NewGuid();
            Guid honest = await Login(users, customer, "honest@example.com", "Honest");
            Guid flooder = await Login(users, customer, "flooder@example.com", "Flooder");

            // The flooder's lookups stall in the database, each holding a pooled connection until it is cancelled.
            var repository = DispatchProxy.Create<IUsersRepository, StallingUsers>();
            var stalling = (StallingUsers)(object)repository;
            stalling.Inner = users;
            stalling.ConnectionString = pooled;
            stalling.Stalled.TryAdd(flooder, true);

            string previousAuth = Environment.GetEnvironmentVariable(GrpcSessionAuth.RequireSessionAuthVariable);
            string previousTimeout = Environment.GetEnvironmentVariable("OWS_CHAT_HANDSHAKE_TIMEOUT_SECONDS");
            Environment.SetEnvironmentVariable(GrpcSessionAuth.RequireSessionAuthVariable, "true");
            Environment.SetEnvironmentVariable("OWS_CHAT_HANDSHAKE_TIMEOUT_SECONDS", "8");
            ChatService.UseDatabasePool(pooled);
            var streams = new List<ChatRoutingTests.Connection>();
            try
            {
                // One address opens more streams than the pool has connections.
                for (int port = 1; port <= 8; port++)
                    streams.Add(Start(repository, customer, flooder, $"ipv4:10.9.0.1:{port}"));

                // Wait for the flood to settle: each stream is either refused or has its lookup running in the
                // database, or the pool is exhausted.
                await WaitUntil(() => stalling.Running == PoolSize ||
                    stalling.Running + streams.Count(s => s.Running.IsCompleted) == streams.Count);

                // Another address still authenticates against the real database, well inside the handshake timeout.
                var other = Start(repository, customer, honest, "ipv4:10.9.0.2:1");
                streams.Add(other);
                await other.Identified.WaitAsync(TimeSpan.FromSeconds(4));
                Assert.False(other.Running.IsCompleted);
                other.Complete();
                await other.Running.WaitAsync(TimeSpan.FromSeconds(5));

                // Because the address got two lookups (all but one of the three a five-connection pool allows,
                // keeping two connections for established streams), and the rest were refused before querying.
                Assert.Equal(2, stalling.Running);
                var refused = streams.Where(s => s != other && s.Running.IsCompleted).ToList();
                Assert.Equal(6, refused.Count);
                Assert.All(refused, s => Assert.Equal(StatusCode.ResourceExhausted,
                    Assert.IsType<RpcException>(s.Running.Exception?.InnerException).StatusCode));
            }
            finally
            {
                ChatService.UseDatabasePool(null);
                foreach (var stream in streams)
                    stream.Complete();
                // The stalled lookups end when the handshake timeout cancels their queries.
                await Task.WhenAll(streams.Select(s => s.Running.ContinueWith(_ => { }))).WaitAsync(TimeSpan.FromSeconds(30));
                Environment.SetEnvironmentVariable(GrpcSessionAuth.RequireSessionAuthVariable, previousAuth);
                Environment.SetEnvironmentVariable("OWS_CHAT_HANDSHAKE_TIMEOUT_SECONDS", previousTimeout);
            }
        }

        private static ChatRoutingTests.Connection Start(IUsersRepository users, Guid customer, Guid session, string peer)
        {
            var connection = new ChatRoutingTests.Connection();
            connection.Identified = connection.Queue(new ClientMessage { PlayerName = "Spoofed" });
            connection.Running = new ChatService(users, null, new ChatLogWriter(null), null)
                .Chat(connection, connection, new ChatRoutingTests.CallContext(customer, session, peer));
            return connection;
        }

        private static async Task WaitUntil(Func<bool> condition)
        {
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (!condition())
            {
                Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for the lookups to start.");
                await Task.Delay(20);
            }
        }

        private async Task<Guid> Login(UsersRepository users, Guid customer, string email, string character)
        {
            SuccessAndErrorMessage registered = await users.RegisterUser(customer, email, "pw", "Chat", "User");
            Assert.True(registered.Success, registered.ErrorMessage);
            PlayerLoginAndCreateSession login = await users.LoginAndCreateSession(customer, email, "pw");
            Assert.True(login.Authenticated, login.ErrorMessage);

            // Chat speaks as the session's selected character; no Characters row is needed for that.
            await using var connection = new NpgsqlConnection(_databases.ConnectionString(SchemaSource.SetupSql));
            Assert.Equal(1, await connection.ExecuteAsync(
                "UPDATE UserSessions SET SelectedCharacterName = @Character WHERE UserSessionGUID = @Session",
                new { Character = character, Session = login.UserSessionGuid.Value }));
            return login.UserSessionGuid.Value;
        }

        /// <summary>
        /// The real repository, except that lookups for <see cref="Stalled"/> sessions open a connection from the same
        /// pool and sleep in the database until cancelled, as a slow or locked query would.
        /// </summary>
        public class StallingUsers : DispatchProxy
        {
            private int _running;
            public IUsersRepository Inner { get; set; }
            public string ConnectionString { get; set; }
            public ConcurrentDictionary<Guid, bool> Stalled { get; } = new();
            public int Running => Volatile.Read(ref _running);

            protected override object Invoke(MethodInfo method, object[] args)
            {
                if (method.Name == nameof(IUsersRepository.GetUserSession) && Stalled.ContainsKey((Guid)args[1]))
                    return Stall((CancellationToken)args[2]);
                try
                {
                    return method.Invoke(Inner, args);
                }
                catch (TargetInvocationException ex) when (ex.InnerException != null)
                {
                    throw ex.InnerException;
                }
            }

            private async Task<GetUserSession> Stall(CancellationToken cancellationToken)
            {
                await using var connection = new NpgsqlConnection(ConnectionString);
                await connection.OpenAsync(cancellationToken);
                Interlocked.Increment(ref _running);
                try
                {
                    await using var sleep = new NpgsqlCommand("SELECT pg_sleep(60)", connection);
                    await sleep.ExecuteNonQueryAsync(cancellationToken);
                    return null;
                }
                finally
                {
                    Interlocked.Decrement(ref _running);
                }
            }
        }
    }
}
