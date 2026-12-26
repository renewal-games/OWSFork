using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using OWSData.Repositories.Implementations.Postgres;
using OWSShared.Options;
using OWSTests.CharacterPersistence;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Exceptions;
using Serilog.Formatting.Compact;
using Xunit;

namespace OWSTests.Database
{
    /// <summary>
    /// Npgsql attaches the failed command to a server error, and Serilog's WithExceptionDetails used to log its bound
    /// parameters: session GUIDs, owner tokens, Steam ids. Each exception here goes through the logger the service's own
    /// Program builds from its own appsettings.json, which still lists WithExceptionDetails, and is read back as the
    /// compact JSON line the service writes.
    /// </summary>
    [Collection(ServiceHostEnvironmentCollection.Name)]
    public class PostgresExceptionLogTests : IClassFixture<PostgresTestDatabases>
    {
        private const string SteamId = "76561198000000493";
        private const string PersonaName = "PersonaInTheLog";

        private readonly PostgresTestDatabases _databases;

        public PostgresExceptionLogTests(PostgresTestDatabases databases)
        {
            _databases = databases;
        }

        public static TheoryData<string> Services => new()
        {
            "OWSPublicAPI", "OWSCharacterPersistence", "OWSGlobalData", "OWSInstanceManagement"
        };

        [PostgresTheory]
        [MemberData(nameof(Services))]
        public async Task ServerError_IsLoggedWithoutTheBoundParameters(string service)
        {
            Guid sessionGUID = Guid.NewGuid();
            Guid ownerToken = Guid.NewGuid();
            PostgresException endSessions = await EndEarlierSessionsError(sessionGUID);
            PostgresException ownerCheck = await OwnerCheckError(ownerToken);
            PostgresException steamLogin = await Assert.ThrowsAsync<PostgresException>(
                () => ReadOnlyUsers().SteamLoginAndCreateSession(Guid.NewGuid(), SteamId, PersonaName));
            Assert.All(new[] { endSessions, ownerCheck, steamLogin }, ex => Assert.NotNull(ex.BatchCommand));

            using ServiceLog log = new(service);

            AssertRedacted(log.Write(endSessions), PostgresErrorCodes.ReadOnlySqlTransaction, sessionGUID.ToString());
            AssertRedacted(log.Write(ownerCheck), PostgresErrorCodes.UndefinedTable, ownerToken.ToString());
            AssertRedacted(log.Write(steamLogin), PostgresErrorCodes.ReadOnlySqlTransaction, SteamId, PersonaName);
        }

        [PostgresTheory]
        [MemberData(nameof(Services))]
        public async Task ServerError_InsideAnotherException_IsLoggedWithoutTheBoundParameters(string service)
        {
            Guid sessionGUID = Guid.NewGuid();
            PostgresException error = await EndEarlierSessionsError(sessionGUID);

            using ServiceLog log = new(service);

            foreach (Exception wrapper in new Exception[]
            {
                new InvalidOperationException("outer", error),
                new AggregateException(new InvalidOperationException("first"), error),
                new UnregisteredException("outer", error),
                new NpgsqlException("outer", error)
            })
            {
                AssertRedacted(log.Write(wrapper), PostgresErrorCodes.ReadOnlySqlTransaction, sessionGUID.ToString());
            }
        }

        [Fact]
        public void PostgresException_KeepsOnlyTheListedDetails()
        {
            var error = new PostgresException("duplicate key", "ERROR", "ERROR", PostgresErrorCodes.UniqueViolation,
                detail: "Key (steamid)=(1) already exists.", hint: "a hint", position: 1, internalPosition: 2,
                internalQuery: "SELECT 1", where: "a context", schemaName: "public", tableName: "users",
                columnName: "steamid", dataTypeName: "varchar", constraintName: "ak_user_steamid", file: "nbtinsert.c",
                line: "1", routine: "_bt_check_unique");

            using ServiceLog log = new("OWSPublicAPI");
            JsonElement detail = Detail(log.Write(error));

            Assert.Equal(
                new[]
                {
                    "ColumnName", "ConstraintName", "DataTypeName", "HResult", "IsTransient", "Message", "Routine",
                    "SchemaName", "Severity", "Source", "SqlState", "TableName", "Type"
                },
                detail.EnumerateObject().Select(p => p.Name).OrderBy(name => name, StringComparer.Ordinal));
            Assert.Equal(typeof(PostgresException).FullName, detail.GetProperty("Type").GetString());
            Assert.Equal("ak_user_steamid", detail.GetProperty("ConstraintName").GetString());
        }

        [Fact]
        public void OperationInProgress_IsLoggedWithoutTheRunningCommand()
        {
            string token = Guid.NewGuid().ToString();
            using var command = new NpgsqlCommand("SELECT @OwnerToken");
            command.Parameters.AddWithValue("OwnerToken", token);

            using ServiceLog log = new("OWSCharacterPersistence");
            string line = log.Write(new NpgsqlOperationInProgressException(command));

            Assert.DoesNotContain(token, line);
            Assert.Contains("already in progress", Detail(line).GetProperty("Message").GetString());
        }

        [Theory]
        [MemberData(nameof(Services))]
        public void OtherExceptions_KeepTheirStockDetails(string service)
        {
            var error = new UnregisteredException("outer", new ArgumentException("bad", "someParameter")) { Data = { ["Key"] = "Value" } };
            var stock = new CapturingSink();
            using (Logger stockLogger = new LoggerConfiguration().Enrich.WithExceptionDetails().WriteTo.Sink(stock).CreateLogger())
            {
                stockLogger.Error(error, "failed");
            }

            using ServiceLog log = new(service);
            string detail = Detail(log.Write(error)).GetRawText();

            Assert.Equal(Detail(stock.Lines.Single()).GetRawText(), detail);
            Assert.Contains("someParameter", detail);
            Assert.Contains("extra", detail);
        }

        /// <summary>LoginGate's query, refused by a read-only session, so the shared database is left alone.</summary>
        private Task<PostgresException> EndEarlierSessionsError(Guid sessionGUID) =>
            Assert.ThrowsAsync<PostgresException>(() => ReadOnlyUsers().EndEarlierSessions(Guid.NewGuid(), sessionGUID));

        /// <summary>The owner check before every owned save, against setup.sql alone, which has no CharacterOwners table.</summary>
        private Task<PostgresException> OwnerCheckError(Guid ownerToken) =>
            Assert.ThrowsAsync<PostgresException>(() => new CharacterOwnersRepository(Storage(_databases.ConnectionString(SchemaSource.SetupSql)))
                .IsStaleOwnerWrite(Guid.NewGuid(), "Someone", ownerToken));

        private UsersRepository ReadOnlyUsers()
        {
            string readOnly = new NpgsqlConnectionStringBuilder(_databases.ConnectionString(SchemaSource.Migrated))
            {
                Options = "-c default_transaction_read_only=on"
            }.ConnectionString;
            return new UsersRepository(Storage(readOnly), NullLogger<UsersRepository>.Instance);
        }

        private static Microsoft.Extensions.Options.IOptions<StorageOptions> Storage(string connectionString) =>
            Microsoft.Extensions.Options.Options.Create(new StorageOptions { OWSDBBackend = "postgres", OWSDBConnectionString = connectionString });

        private static void AssertRedacted(string line, string sqlState, params string[] secrets)
        {
            // The state is also in the exception text, so look for it in the details.
            Assert.Contains($"\"SqlState\":\"{sqlState}\"", Detail(line).GetRawText());
            Assert.All(secrets, secret => Assert.DoesNotContain(secret, line, StringComparison.OrdinalIgnoreCase));
        }

        private static JsonElement Detail(string line)
        {
            using JsonDocument json = JsonDocument.Parse(line);
            return json.RootElement.GetProperty("ExceptionDetail").Clone();
        }

        /// <summary>An exception type Serilog.Exceptions has no destructurer for, so it reads the properties by reflection.</summary>
        private sealed class UnregisteredException : Exception
        {
            public UnregisteredException(string message, Exception inner) : base(message, inner)
            {
            }

            public string Extra => "extra";
        }

        /// <summary>The logger a service's Program configures, with a sink added that keeps what it writes.</summary>
        private sealed class ServiceLog : IDisposable
        {
            private readonly ILogger _previous = Log.Logger;
            private readonly CapturingSink _sink = new();
            private readonly IHost _host;
            private readonly ILogger _logger;

            public ServiceLog(string service)
            {
                string settings = Path.Combine(PostgresTestDatabases.FindRepoRoot(), "src", service, "appsettings.json");
                IHostBuilder builder = service switch
                {
                    "OWSPublicAPI" => OWSPublicAPI.Program.CreateHostBuilder(Array.Empty<string>()),
                    "OWSCharacterPersistence" => OWSCharacterPersistence.Program.CreateHostBuilder(Array.Empty<string>()),
                    "OWSGlobalData" => OWSGlobalData.Program.CreateHostBuilder(Array.Empty<string>()),
                    "OWSInstanceManagement" => OWSInstanceManagement.Program.CreateHostBuilder(Array.Empty<string>()),
                    _ => throw new ArgumentOutOfRangeException(nameof(service), service, null)
                };

                // OWSInstanceManagement's Startup needs them for its health check; the same values as InstanceManagementHost.
                Environment.SetEnvironmentVariable("RabbitMQOptions__RabbitMQHostName", "localhost");
                Environment.SetEnvironmentVariable("RabbitMQOptions__RabbitMQUserName", "guest");
                Environment.SetEnvironmentVariable("RabbitMQOptions__RabbitMQPassword", "guest");

                // Built but never started: only its logger is used. ReadFrom.Services picks the sink up.
                _host = builder
                    .ConfigureAppConfiguration(configuration => configuration.AddJsonFile(settings))
                    .ConfigureServices(services => services.AddSingleton<ILogEventSink>(_sink))
                    .Build();
                Assert.Contains("WithExceptionDetails",
                    _host.Services.GetRequiredService<IConfiguration>().GetSection("Serilog:Enrich").Get<string[]>());
                _logger = _host.Services.GetRequiredService<ILogger>();
            }

            public string Write(Exception exception)
            {
                string id = Guid.NewGuid().ToString("N");
                _logger.ForContext("TestEvent", id).Error(exception, "failed");
                return _sink.Lines.Single(line => line.Contains(id));
            }

            public void Dispose()
            {
                // Resolving the logger also made it the static one.
                Log.Logger = _previous;
                _host.Dispose();
            }
        }

        private sealed class CapturingSink : ILogEventSink
        {
            private readonly RenderedCompactJsonFormatter _formatter = new();
            private readonly List<string> _lines = new();

            public IReadOnlyList<string> Lines
            {
                get
                {
                    lock (_lines)
                    {
                        return _lines.ToList();
                    }
                }
            }

            public void Emit(LogEvent logEvent)
            {
                using var line = new StringWriter();
                _formatter.Format(logEvent, line);
                lock (_lines)
                {
                    _lines.Add(line.ToString());
                }
            }
        }
    }
}
