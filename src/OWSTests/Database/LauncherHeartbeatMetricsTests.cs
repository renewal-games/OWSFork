using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Dapper;
using Npgsql;
using OWSData.Models;
using OWSData.Repositories.Implementations.Postgres;
using OWSShared.Options;
using Xunit;

namespace OWSTests.Database
{
    /// <summary>
    /// Issue #619. A dead zone host's MapInstances rows are cleaned up, so only WorldServers.LastHeartbeat can show it is
    /// gone. Runs the ows_launcher query Alloy exports (ows-load-queries.yaml) as a role holding only the grants
    /// documented in hetzner-dev.md.
    /// </summary>
    public class LauncherHeartbeatMetricsTests : IClassFixture<PostgresTestDatabases>
    {
        private const string MonitorRole = "alloy_monitor";

        private readonly PostgresTestDatabases _databases;

        public LauncherHeartbeatMetricsTests(PostgresTestDatabases databases)
        {
            _databases = databases;
        }

        [PostgresTheory]
        [InlineData(SchemaSource.SetupSql, "UTC")]
        [InlineData(SchemaSource.SetupSql, "Asia/Tokyo")]
        [InlineData(SchemaSource.Migrated, "UTC")]
        [InlineData(SchemaSource.Migrated, "Asia/Tokyo")]
        public async Task ExportsTheHeartbeatAgeOfActiveLaunchersOnly(SchemaSource source, string timeZone)
        {
            await using NpgsqlConnection connection = await Open(source);
            Guid customerGUID = Guid.NewGuid();
            int silent = await SeedWorldServer(connection, customerGUID, "NOW() - INTERVAL '10 minutes'");
            int live = await SeedWorldServer(connection, customerGUID, "NOW()");
            int neverCheckedIn = await SeedWorldServer(connection, customerGUID, "NULL");
            int stopped = await SeedWorldServer(connection, customerGUID, "NOW() - INTERVAL '10 minutes'");
            var shutdown = await InstanceManagement(source).ShutDownWorldServer(customerGUID, stopped);
            Assert.True(shutdown.Success, shutdown.ErrorMessage);

            Dictionary<string, LauncherMetrics> launchers = await AsMonitorRole(connection, async role =>
            {
                await connection.ExecuteAsync(DocumentedGrants(role));
                await connection.ExecuteAsync($"SET TIME ZONE '{timeZone}'; SET ROLE {role}");
                return (await connection.QueryAsync<LauncherMetrics>(ExportedQuery("ows_launcher"))).ToDictionary(row => row.world_server);
            });

            LauncherMetrics silentRow = launchers[silent.ToString()];
            Assert.InRange(silentRow.heartbeat_age_seconds.Value, 600, 660);
            Assert.Equal(0, silentRow.heartbeat_missing);
            Assert.Equal(ServerRegions.Default, silentRow.region);

            LauncherMetrics liveRow = launchers[live.ToString()];
            Assert.InRange(liveRow.heartbeat_age_seconds.Value, 0, 60);
            Assert.Equal(0, liveRow.heartbeat_missing);

            LauncherMetrics neverCheckedInRow = launchers[neverCheckedIn.ToString()];
            Assert.Null(neverCheckedInRow.heartbeat_age_seconds);
            Assert.Equal(1, neverCheckedInRow.heartbeat_missing);

            Assert.DoesNotContain(stopped.ToString(), launchers.Keys);
        }

        /// <summary>An API box whose monitor role still has the grants from before ows_launcher loses only ows_launcher.</summary>
        [PostgresFact]
        public async Task WithoutTheNewGrants_OnlyTheLauncherQueryFails()
        {
            // ows_zone reads MapInstances columns that only the migrations add.
            await using NpgsqlConnection connection = await Open(SchemaSource.Migrated);

            await AsMonitorRole(connection, async role =>
            {
                await connection.ExecuteAsync(DocumentedGrants(role).Replace(", serverstatus, lastheartbeat", ""));
                await connection.ExecuteAsync($"SET ROLE {role}");

                await connection.QueryAsync(ExportedQuery("ows_zone"));
                var denied = await Assert.ThrowsAsync<PostgresException>(() => connection.QueryAsync(ExportedQuery("ows_launcher")));
                Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);
                return true;
            });
        }

        private sealed class LauncherMetrics
        {
            // Named as the exported columns, which Alloy turns into ows_launcher_<column>.
            public string world_server { get; set; }
            public string region { get; set; }
            public double? heartbeat_age_seconds { get; set; }
            public int heartbeat_missing { get; set; }
        }

        private async Task<NpgsqlConnection> Open(SchemaSource source)
        {
            var connection = new NpgsqlConnection(_databases.ConnectionString(source));
            await connection.OpenAsync();
            return connection;
        }

        private InstanceManagementRepository InstanceManagement(SchemaSource source) =>
            new(Microsoft.Extensions.Options.Options.Create(new StorageOptions { OWSDBBackend = "postgres", OWSDBConnectionString = _databases.ConnectionString(source) }));

        /// <summary>Creates a monitor role as the docs do, for <paramref name="action"/>. Roles are server-wide, so its name is unique.</summary>
        private static async Task<T> AsMonitorRole<T>(NpgsqlConnection connection, Func<string, Task<T>> action)
        {
            string role = $"ows_test_monitor_{Guid.NewGuid():N}";
            await connection.ExecuteAsync($"CREATE ROLE {role}; GRANT pg_monitor TO {role}");
            try
            {
                return await action(role);
            }
            finally
            {
                await connection.ExecuteAsync($"RESET ROLE; DROP OWNED BY {role}; DROP ROLE {role}");
            }
        }

        // lastHeartbeatSql is a SQL expression, always one of the literals in this file.
        private static Task<int> SeedWorldServer(NpgsqlConnection connection, Guid customerGUID, string lastHeartbeatSql) =>
            connection.ExecuteScalarAsync<int>(
                $@"INSERT INTO WorldServers (CustomerGUID, ServerIP, MaxNumberOfInstances, ActiveStartTime, ServerStatus, StartingMapInstancePort, ServerRegion, LastHeartbeat)
                  VALUES (@CustomerGUID, '10.0.0.1', 10, NOW(), 1, 7778, @ServerRegion, {lastHeartbeatSql})
                  RETURNING WorldServerID",
                new { CustomerGUID = customerGUID, ServerRegion = ServerRegions.Default });

        /// <summary>The SQL of one top-level entry's "query: |" block in ows-load-queries.yaml.</summary>
        private static string ExportedQuery(string name)
        {
            string yaml = ReadRepoFile("scripts", "hetzner", "alloy", "ows-load-queries.yaml");
            Match query = Regex.Match(yaml, $@"^{name}:\n  query: \|\n(?<sql>(?:    .*\n)+)", RegexOptions.Multiline);
            Assert.True(query.Success, $"ows-load-queries.yaml has no {name} query.");
            return query.Groups["sql"].Value;
        }

        /// <summary>The monitor role's table grants in hetzner-dev.md, for <paramref name="role"/>.</summary>
        private static string DocumentedGrants(string role)
        {
            string docs = ReadRepoFile("docs", "hosting", "hetzner-dev.md");
            MatchCollection grants = Regex.Matches(docs, $@"^GRANT SELECT .* TO {MonitorRole};$", RegexOptions.Multiline);
            Assert.NotEmpty(grants);
            return string.Join("\n", grants.Select(grant => grant.Value)).Replace(MonitorRole, role);
        }

        private static string ReadRepoFile(params string[] path) =>
            File.ReadAllText(Path.Combine(path.Prepend(PostgresTestDatabases.FindRepoRoot()).ToArray())).Replace("\r\n", "\n");
    }
}
