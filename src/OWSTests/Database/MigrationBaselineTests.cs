using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using Npgsql;
using OWSData.Health;
using Xunit;

namespace OWSTests.Database
{
    /// <summary>
    /// OWSDatabaseMigrations --baseline adopts a database that already has the schema by journaling every manifest script
    /// without running it. A script in its BaselineChecks list is journaled only when its change is in place, so a
    /// database whose login functions predate LoginLockAndSessionReplace keeps that script pending and the next normal run
    /// applies it. Runs the built OWSDatabaseMigrations as a process: referencing it would bring its Npgsql (10) into
    /// OWSTests, which tests OWSData on Npgsql 8.
    /// </summary>
    public class MigrationBaselineTests : IClassFixture<PostgresTestDatabases>
    {
        private const string LoginScript = "SamsaraUpdates/LoginLockAndSessionReplace_2026-11-01.sql";
        private const string QuestScript = "SamsaraUpdates/AddQuestTable_2026-08-02.sql";
        private const string TicketsScript = "SamsaraUpdates/AddJoinTickets_2026-10-21.sql";
        private const string OwnersScript = "SamsaraUpdates/AddCharacterOwners_2026-10-22.sql";
        private const string HandoverScript = "SamsaraUpdates/AddCharacterOwnerHandover_2026-10-22.sql";
        private const string SaveOrderingScript = "SamsaraUpdates/AddCharacterSaveOrdering_2026-11-19.sql";

        private readonly PostgresTestDatabases _databases;

        public MigrationBaselineTests(PostgresTestDatabases databases)
        {
            _databases = databases;
        }

        [PostgresTheory]
        [InlineData("DROP TABLE Quest", "quest", QuestScript)]
        [InlineData("DROP TABLE JoinTickets", "jointickets", TicketsScript, OwnersScript, HandoverScript)]
        [InlineData("DROP TABLE CharacterOwners", "characterowners", OwnersScript, HandoverScript, SaveOrderingScript)]
        [InlineData("ALTER TABLE JoinTickets DROP COLUMN CancelledAt", "jointickets.cancelledat", OwnersScript)]
        [InlineData("ALTER TABLE JoinTickets DROP COLUMN HandoffOwnerToken", "jointickets.handoffownertoken", HandoverScript)]
        [InlineData("ALTER TABLE CharacterOwners DROP COLUMN PreviousOwnerUntil", "characterowners.previousowneruntil", HandoverScript)]
        public async Task Baseline_LeavesMissingChangesPending_AndUpgradeRestoresThem(
            string dropSql, string missingObject, params string[] pending)
        {
            // The fixture applies the manifest directly, so there is no journal yet.
            string connectionString = await _databases.CreateDatabaseAsync(SchemaSource.Migrated);
            await Execute(connectionString, dropSql);

            await RunMigrations(connectionString, "--baseline");

            Assert.Equal(pending, PostgresTestDatabases.ManifestScripts().Except(await Journal(connectionString)));
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            // The health check looks for the last manifest script first and reports only that one when it is pending.
            string expectedProblem = pending.Contains(SchemaVersionCheck.ExpectedLastScript) ? SchemaVersionCheck.ExpectedLastScript : missingObject;
            Assert.Contains(expectedProblem, await SchemaVersionCheck.FindProblemAsync(connection, CancellationToken.None));

            await RunMigrations(connectionString);

            Assert.Null(await SchemaVersionCheck.FindProblemAsync(connection, CancellationToken.None));
            Assert.Equal(PostgresTestDatabases.ManifestScripts().OrderBy(s => s), (await Journal(connectionString)).OrderBy(s => s));
        }

        [PostgresFact]
        public async Task Upgrade_RefusesPopulatedSetupDatabase_WithoutDroppingCharacters()
        {
            string connectionString = await _databases.CreateDatabaseAsync(SchemaSource.SetupSql);
            await using var connection = new NpgsqlConnection(connectionString);
            var customer = new { CustomerGUID = Guid.NewGuid() };
            await connection.ExecuteAsync(
                @"INSERT INTO Characters (CustomerGUID, Email, CharName, X, Y, Z, Perception, Acrobatics, Climb, Stealth, ClassID)
                  VALUES (@CustomerGUID, '', 'Survivor', 0, 0, 0, 0, 0, 0, 0, 0)", customer);

            var (exitCode, output) = await RunMigrationProcess(connectionString);

            Assert.True(exitCode != 0, output);
            Assert.Contains("--baseline", output);
            Assert.True(await connection.ExecuteScalarAsync<bool>(
                "SELECT EXISTS (SELECT 1 FROM Characters WHERE CustomerGUID = @CustomerGUID AND CharName = 'Survivor')", customer));
        }

        [PostgresFact]
        public async Task Upgrade_AppliesManifest_WhenSetupDatabaseIsFresh()
        {
            string connectionString = await _databases.CreateDatabaseAsync(SchemaSource.SetupSql);

            await RunMigrations(connectionString);

            Assert.Equal(PostgresTestDatabases.ManifestScripts().OrderBy(s => s), (await Journal(connectionString)).OrderBy(s => s));
        }

        [PostgresFact]
        public async Task Baseline_LeavesLoginScriptPending_WhenFunctionsPredateIt_AndUpgradeAppliesIt()
        {
            string connectionString = await _databases.CreateDatabaseAsync(SchemaSource.Migrated);

            // An older database: the login functions as LoginBackoff (password) and BcryptPasswordHashes (Steam) left them.
            await Execute(connectionString, Script("SamsaraUpdates/BcryptPasswordHashes_2026-10-30.sql"));
            await Execute(connectionString, Script("SamsaraUpdates/LoginBackoff_2026-10-30.sql"));
            Assert.False(await LoginFunctionsAreCurrent(connectionString));

            await RunMigrations(connectionString, "--baseline");

            List<string> journal = await Journal(connectionString);
            Assert.DoesNotContain(LoginScript, journal);
            Assert.Equal(PostgresTestDatabases.ManifestScripts().Where(s => s != LoginScript).OrderBy(s => s), journal.OrderBy(s => s));

            string upgrade = await RunMigrations(connectionString);

            Assert.Contains(LoginScript, upgrade);
            Assert.Contains("Applied 1 script(s).", upgrade);
            Assert.Contains(LoginScript, await Journal(connectionString));
            Assert.True(await LoginFunctionsAreCurrent(connectionString));
        }

        // A database from before the stats, quest and ability save order (issue #247): every save writes those columns,
        // so baseline must leave the script for the next upgrade to apply instead of journaling it unrun.
        [PostgresFact]
        public async Task Baseline_LeavesSaveOrderingScriptPending_WhenItsColumnsAreMissing_AndUpgradeAppliesIt()
        {
            string connectionString = await _databases.CreateDatabaseAsync(SchemaSource.Migrated);
            await Execute(connectionString, @"
                ALTER TABLE CharStats DROP COLUMN SaveOwnerToken, DROP COLUMN SaveSequence, DROP COLUMN SaveReceivedAt, DROP COLUMN HighestSaveSequence;
                ALTER TABLE CharQuests DROP COLUMN SaveOwnerToken, DROP COLUMN SaveSequence, DROP COLUMN SaveReceivedAt, DROP COLUMN HighestSaveSequence;
                ALTER TABLE CharAbilities DROP COLUMN SaveOwnerToken, DROP COLUMN SaveSequence, DROP COLUMN SaveReceivedAt, DROP COLUMN HighestSaveSequence;
                ALTER TABLE CharacterOwners DROP COLUMN SequencedSaves, DROP COLUMN PreviousOwnerSequencedSaves;");
            Assert.Equal(0, await SaveOrderingColumns(connectionString));

            await RunMigrations(connectionString, "--baseline");

            List<string> journal = await Journal(connectionString);
            Assert.DoesNotContain(SaveOrderingScript, journal);
            Assert.Equal(PostgresTestDatabases.ManifestScripts().Where(s => s != SaveOrderingScript).OrderBy(s => s), journal.OrderBy(s => s));

            string upgrade = await RunMigrations(connectionString);

            Assert.Contains(SaveOrderingScript, upgrade);
            Assert.Contains("Applied 1 script(s).", upgrade);
            Assert.Contains(SaveOrderingScript, await Journal(connectionString));
            Assert.Equal(14, await SaveOrderingColumns(connectionString));
        }

        private static async Task<long> SaveOrderingColumns(string connectionString)
        {
            await using var connection = new NpgsqlConnection(connectionString);
            return await connection.ExecuteScalarAsync<long>(
                "SELECT COUNT(*) FROM information_schema.columns WHERE table_schema = 'public' AND (" +
                "(table_name IN ('charstats', 'charquests', 'charabilities') AND column_name IN ('saveownertoken', 'savesequence', 'savereceivedat', 'highestsavesequence')) " +
                "OR (table_name = 'characterowners' AND column_name IN ('sequencedsaves', 'previousownersequencedsaves')))");
        }

        [PostgresFact]
        public async Task Baseline_JournalsLoginScript_WhenFunctionsAreCurrent()
        {
            // A fresh install's setup.sql already has the current login functions.
            Assert.True(await LoginFunctionsAreCurrent(_databases.ConnectionString(SchemaSource.SetupSql)));

            // Baseline on a database with every script's changes. setup.sql alone is not one: it lacks the unique
            // character name index, so --baseline rightly leaves UniqueCharacterNames_2026-10-30.sql pending there.
            string connectionString = await _databases.CreateDatabaseAsync(SchemaSource.Migrated);
            Assert.True(await LoginFunctionsAreCurrent(connectionString));

            await RunMigrations(connectionString, "--baseline");

            Assert.Equal(PostgresTestDatabases.ManifestScripts().OrderBy(s => s), (await Journal(connectionString)).OrderBy(s => s));
        }

        /// <summary>The Steam first-login lock is in, and neither login function deletes the account's sessions.</summary>
        private static async Task<bool> LoginFunctionsAreCurrent(string connectionString)
        {
            await using var connection = new NpgsqlConnection(connectionString);
            Dictionary<string, string> bodies = (await connection.QueryAsync<(string Name, string Body)>(
                    "SELECT proname, prosrc FROM pg_proc WHERE pronamespace = 'public'::regnamespace " +
                    "AND proname IN ('playerloginandcreatesession', 'steamloginandcreatesession')"))
                .ToDictionary(f => f.Name, f => f.Body);

            Assert.Equal(2, bodies.Count);
            return bodies["steamloginandcreatesession"].Contains("pg_advisory_xact_lock")
                && bodies.Values.All(body => !body.Contains("DELETE FROM UserSessions", StringComparison.OrdinalIgnoreCase));
        }

        private static async Task<List<string>> Journal(string connectionString)
        {
            await using var connection = new NpgsqlConnection(connectionString);
            return (await connection.QueryAsync<string>("SELECT scriptname FROM schemaversions")).ToList();
        }

        private static string Script(string manifestEntry) =>
            File.ReadAllText(Path.Combine(PostgresTestDatabases.FindRepoRoot(), "Databases", "Postgres", manifestEntry.Replace('/', Path.DirectorySeparatorChar)));

        private static async Task Execute(string connectionString, string sql)
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.ExecuteAsync(sql);
        }

        /// <summary>Runs OWSDatabaseMigrations against the database, asserts it succeeded, and returns its output.</summary>
        private static async Task<string> RunMigrations(string connectionString, params string[] extraArgs)
        {
            var (exitCode, output) = await RunMigrationProcess(connectionString, extraArgs);
            Assert.True(exitCode == 0, $"OWSDatabaseMigrations {string.Join(" ", extraArgs)} exited {exitCode}:\n{output}");
            return output;
        }

        private static async Task<(int ExitCode, string Output)> RunMigrationProcess(string connectionString, params string[] extraArgs)
        {
            var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            start.Environment.Remove("OWS_MIGRATIONS_BASELINE");
            start.ArgumentList.Add(MigrationsAssembly());
            start.ArgumentList.Add("--connection-string");
            start.ArgumentList.Add(connectionString);
            start.ArgumentList.Add("--scripts");
            start.ArgumentList.Add(Path.Combine(PostgresTestDatabases.FindRepoRoot(), "Databases", "Postgres"));
            foreach (string arg in extraArgs)
            {
                start.ArgumentList.Add(arg);
            }

            using Process process = Process.Start(start);
            Task<string> stdout = process.StandardOutput.ReadToEndAsync();
            Task<string> stderr = process.StandardError.ReadToEndAsync();
            using (var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2)))
            {
                await process.WaitForExitAsync(timeout.Token);
            }

            return (process.ExitCode, await stdout + await stderr);
        }

        /// <summary>OWSDatabaseMigrations.dll from the same configuration and framework as this test assembly.</summary>
        private static string MigrationsAssembly()
        {
            // <repo>/src/OWSTests/bin/<Configuration>/<TargetFramework>/
            var testOutput = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            string assembly = Path.Combine(PostgresTestDatabases.FindRepoRoot(), "src", "OWSDatabaseMigrations", "bin",
                testOutput.Parent.Name, testOutput.Name, "OWSDatabaseMigrations.dll");

            Assert.True(File.Exists(assembly), $"{assembly} is missing. Build OWS.sln; OWSTests does not reference OWSDatabaseMigrations.");
            return assembly;
        }
    }
}
