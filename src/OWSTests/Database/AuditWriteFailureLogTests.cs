using System;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using Dapper;
using Npgsql;
using OWSData.Repositories.Implementations.Postgres;
using OWSShared.Options;
using OWSTests.Grpc;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Exceptions;
using Serilog.Formatting.Compact;
using Xunit;

namespace OWSTests.Database
{
    /// <summary>
    /// What a failed audit write puts in the log. Container logs leave the box, and a public API actor names a player (a
    /// password login's is the email), so that source's actor must not be in the line, its properties or the exception.
    /// Each event is rendered as the services render it: compact JSON with Serilog.Exceptions' details.
    /// In the session-auth collection because it swaps the static logger, which needs a non-parallel collection.
    /// </summary>
    [Collection(SessionAuthEnvironmentCollection.Name)]
    public class AuditWriteFailureLogTests : IClassFixture<PostgresTestDatabases>
    {
        private const string UnreachableDatabase = "Host=127.0.0.1;Port=1;Database=ows;Username=ows;Password=ows;Timeout=2;Pooling=false";
        private const string Email = "player@example.com";
        private const string StaffActor = "Staff (steam:42)";

        private readonly PostgresTestDatabases _databases;

        public AuditWriteFailureLogTests(PostgresTestDatabases databases)
        {
            _databases = databases;
        }

        [Fact]
        public async Task UnreachableDatabase_PublicApiActorStaysOutOfTheLog()
        {
            AssertPublicApiFailure(await FailedAdd(UnreachableDatabase, "publicapi", Email, "user_login", "password"));
        }

        [Fact]
        public async Task UnreachableDatabase_OtherSourcesKeepTheirActor()
        {
            AssertStaffFailure(await FailedAdd(UnreachableDatabase, "management", StaffActor, "admin_change", "POST /api/x"));
        }

        /// <summary>
        /// The server refuses the insert. Unlike a failed connection, that exception carries the failed command, and
        /// Serilog.Exceptions writes out the command's parameters.
        /// </summary>
        [PostgresFact]
        public async Task RefusedInsert_PublicApiActorStaysOutOfTheLog()
        {
            string database = await DatabaseWithoutAuditLog();
            AssertPublicApiFailure(await FailedAdd(database, "publicapi", Email, "user_login", "password"), "42P01");
        }

        [PostgresFact]
        public async Task RefusedInsert_OtherSourcesKeepTheirActor()
        {
            string database = await DatabaseWithoutAuditLog();
            AssertStaffFailure(await FailedAdd(database, "management", StaffActor, "admin_change", "POST /api/x"), "42P01");
        }

        private static void AssertPublicApiFailure(string line, string sqlState = null)
        {
            Assert.DoesNotContain(Email, line, StringComparison.OrdinalIgnoreCase);
            AssertFailure(line, "publicapi", "user_login", "password", sqlState);
        }

        private static void AssertStaffFailure(string line, string sqlState = null)
        {
            JsonElement json = AssertFailure(line, "management", "admin_change", "POST /api/x", sqlState);
            Assert.Equal(StaffActor, json.GetProperty("AuditActor").GetString());
            Assert.Contains(StaffActor, json.GetProperty("@m").GetString());
        }

        private static JsonElement AssertFailure(string line, string source, string action, string target, string sqlState)
        {
            JsonElement json = JsonDocument.Parse(line).RootElement;
            Assert.StartsWith("audit_write_failed ", json.GetProperty("@m").GetString());
            Assert.Equal("Error", json.GetProperty("@l").GetString());
            Assert.Equal(source, json.GetProperty("AuditSource").GetString());
            Assert.Equal(action, json.GetProperty("AuditAction").GetString());
            Assert.Equal(target, json.GetProperty("AuditTarget").GetString());

            // The cause still reaches the log.
            Assert.Contains("Npgsql.", json.GetProperty("@x").GetString());
            if (sqlState != null)
            {
                Assert.Contains(sqlState, json.GetProperty("@x").GetString());
            }
            return json;
        }

        /// <summary>Runs an Add that has to fail and returns the one log line it wrote.</summary>
        private static async Task<string> FailedAdd(string connectionString, string source, string actor, string action, string target)
        {
            var repository = new AuditRepository(Microsoft.Extensions.Options.Options.Create(new StorageOptions { OWSDBConnectionString = connectionString }));
            using var log = new CapturedLog();
            await repository.Add(Guid.NewGuid(), source, actor, action, target, new { result = "ok" });
            return Assert.Single(log.Lines());
        }

        private async Task<string> DatabaseWithoutAuditLog()
        {
            string connectionString = await _databases.CreateDatabaseAsync(SchemaSource.Migrated);
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.ExecuteAsync("DROP TABLE AuditLog");
            return connectionString;
        }

        private sealed class CapturedLog : ILogEventSink, IDisposable
        {
            private readonly ILogger _previous = Log.Logger;
            private readonly RenderedCompactJsonFormatter _formatter = new();
            private readonly StringWriter _output = new();

            public CapturedLog()
            {
                Log.Logger = new LoggerConfiguration().Enrich.WithExceptionDetails().WriteTo.Sink(this).CreateLogger();
            }

            public void Emit(LogEvent logEvent)
            {
                lock (_output)
                {
                    _formatter.Format(logEvent, _output);
                }
            }

            public string[] Lines()
            {
                lock (_output)
                {
                    return _output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                }
            }

            public void Dispose()
            {
                Log.Logger = _previous;
            }
        }
    }
}
