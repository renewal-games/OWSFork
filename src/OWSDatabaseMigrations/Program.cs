using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DbUp;
using DbUp.Engine;
using Npgsql;

namespace OWSDatabaseMigrations
{
    /// <summary>
    /// Applies the Postgres schema scripts under Databases/Postgres in the order defined by
    /// migration-manifest.txt, journaling applied scripts in the schemaversions table so each
    /// runs exactly once. Run with --baseline against a database that already has the schema
    /// to record every manifest script as applied without executing anything (except scripts
    /// in BaselineChecks whose changes are missing, which stay pending).
    /// </summary>
    public static class Program
    {
        public static int Main(string[] args)
        {
            string connectionString = GetArg(args, "--connection-string")
                ?? Environment.GetEnvironmentVariable("OWS_DB_CONNECTION_STRING")
                ?? Environment.GetEnvironmentVariable("DATABASE_CONNECTION_STRING");

            string scriptsDir = GetArg(args, "--scripts")
                ?? Environment.GetEnvironmentVariable("OWS_MIGRATIONS_SCRIPTS")
                ?? Path.Combine("..", "..", "Databases", "Postgres");

            bool baseline = args.Contains("--baseline")
                || string.Equals(Environment.GetEnvironmentVariable("OWS_MIGRATIONS_BASELINE"), "true", StringComparison.OrdinalIgnoreCase);

            if (string.IsNullOrWhiteSpace(connectionString))
            {
                Console.Error.WriteLine("No connection string. Pass --connection-string or set OWS_DB_CONNECTION_STRING / DATABASE_CONNECTION_STRING.");
                return 1;
            }

            string manifestPath = Path.Combine(scriptsDir, "migration-manifest.txt");
            if (!File.Exists(manifestPath))
            {
                Console.Error.WriteLine($"Manifest not found: {manifestPath}");
                return 1;
            }

            List<SqlScript> scripts;
            try
            {
                scripts = LoadScripts(scriptsDir, manifestPath);
            }
            catch (FileNotFoundException ex)
            {
                Console.Error.WriteLine(ex.Message);
                return 1;
            }

            Console.WriteLine($"{scripts.Count} script(s) in manifest ({manifestPath}).");

            return baseline ? Baseline(connectionString, scripts) : Upgrade(connectionString, scripts);
        }

        private static List<SqlScript> LoadScripts(string scriptsDir, string manifestPath)
        {
            var scripts = new List<SqlScript>();
            int order = 0;

            foreach (string rawLine in File.ReadAllLines(manifestPath))
            {
                string line = rawLine.Trim();
                if (line.Length == 0 || line.StartsWith("#"))
                {
                    continue;
                }

                string scriptPath = Path.Combine(scriptsDir, line.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(scriptPath))
                {
                    throw new FileNotFoundException($"Manifest entry not found on disk: {scriptPath}");
                }

                // RunGroupOrder pins execution to manifest order regardless of file names.
                scripts.Add(new SqlScript(line, File.ReadAllText(scriptPath), new SqlScriptOptions
                {
                    ScriptType = DbUp.Support.ScriptType.RunOnce,
                    RunGroupOrder = order++
                }));
            }

            return scripts;
        }

        private static int Upgrade(string connectionString, List<SqlScript> scripts)
        {
            // Early manifest scripts drop and recreate Characters. Refuse replay before
            // DbUp creates a journal on an existing database.
            if (HasExistingSchemaWithoutJournal(connectionString))
            {
                Console.Error.WriteLine(
                    "This database already has an OWS schema but no schemaversions journal. " +
                    "Verify the schema is up to date before adopting it with --baseline (or OWS_MIGRATIONS_BASELINE=true).");
                return 1;
            }

            UpgradeEngine upgrader = DeployChanges.To
                .PostgresqlDatabase(connectionString)
                .WithScripts(scripts)
                // Postgres dollar-quoting ($function$ ... $function$) would otherwise be
                // parsed as DbUp substitution variables.
                .WithVariablesDisabled()
                // Several legacy scripts carry their own BEGIN/COMMIT (written for psql),
                // which conflicts with an outer DbUp transaction. Scripts that want
                // atomicity manage it themselves.
                .WithoutTransaction()
                .LogToConsole()
                .Build();

            DatabaseUpgradeResult result = upgrader.PerformUpgrade();
            if (!result.Successful)
            {
                Console.Error.WriteLine($"Migration failed on '{result.ErrorScript?.Name}': {result.Error}");
                return 1;
            }

            Console.WriteLine(result.Scripts.Any()
                ? $"Applied {result.Scripts.Count()} script(s)."
                : "Database is up to date.");
            return 0;
        }

        // Records the manifest scripts as already applied, creating the same journal table
        // DbUp's Postgres provider uses. For adopting the runner on an existing database.
        private static int Baseline(string connectionString, List<SqlScript> scripts)
        {
            using var connection = new NpgsqlConnection(connectionString);
            connection.Open();

            using (var createJournal = new NpgsqlCommand(
                "CREATE TABLE IF NOT EXISTS schemaversions (" +
                "schemaversionsid serial NOT NULL PRIMARY KEY, " +
                "scriptname character varying(255) NOT NULL, " +
                "applied timestamp without time zone NOT NULL)", connection))
            {
                createJournal.ExecuteNonQuery();
            }

            int marked = 0;
            var pending = new List<string>();
            foreach (SqlScript script in scripts)
            {
                if (BaselineChecks.TryGetValue(script.Name, out string check) && !IsInPlace(connection, check))
                {
                    pending.Add(script.Name);
                    continue;
                }

                using var insert = new NpgsqlCommand(
                    "INSERT INTO schemaversions (scriptname, applied) " +
                    "SELECT @name, now() AT TIME ZONE 'utc' " +
                    "WHERE NOT EXISTS (SELECT 1 FROM schemaversions WHERE scriptname = @name)", connection);
                insert.Parameters.AddWithValue("name", script.Name);
                marked += insert.ExecuteNonQuery();
            }

            Console.WriteLine($"Baseline complete: {marked} script(s) marked as applied without executing.");
            if (pending.Count > 0)
            {
                Console.WriteLine($"Left pending because the database lacks their changes: {string.Join(", ", pending)}. " +
                    "Run again without --baseline to apply them.");
            }
            return 0;
        }

        // Baseline assumes the database already has every manifest script's changes. For the scripts listed here it
        // checks instead: when the query returns false the script is not journaled, so the next normal run applies it.
        // List only scripts that are safe to run on a database that has the rest of the schema.
        private static readonly IReadOnlyDictionary<string, string> BaselineChecks = new Dictionary<string, string>
        {
            // Every standalone stats, quests, abilities, currency and custom data save that sends a SaveSeq uses this table;
            // without it each one fails.
            ["SamsaraUpdates/AddCharacterSaveOrders_2027-01-01.sql"] =
                "SELECT to_regclass('public.charactersaveorders') IS NOT NULL",

            // Guild storage transfers and character restores read these columns, and transfers write the receipts.
            ["SamsaraUpdates/GuildStorageTransfers_2026-11-28.sql"] =
                "SELECT (SELECT COUNT(*) FROM information_schema.columns WHERE table_schema = 'public' " +
                "    AND (table_name, column_name) IN (('guildstorage', 'guildstorageid'), ('guildstorage', 'instanceid'), " +
                "        ('guildstorage', 'sourcestackquantity'), ('guild', 'storageversion'), " +
                "        ('characters', 'guildstoragetransferseq'), ('guildstoragetransferreceipts', 'requestdigest'))) = 6",

            ["SamsaraUpdates/MapReservationAge_2026-12-27.sql"] =
                "SELECT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = 'public' " +
                "    AND table_name = 'charonmapinstance' AND column_name = 'reservedat')",

            // With a SaveSeq, every reward claim writes these columns and UpdateCharacterData reads them; without them
            // each one fails.
            ["SamsaraUpdates/AddQuestClaimSaveSeq_2026-12-20.sql"] =
                "SELECT (SELECT COUNT(*) FROM information_schema.columns WHERE table_schema = 'public' " +
                "    AND table_name = 'charquests' AND column_name IN ('claimsaveseq', 'claimsaveseqowner')) = 2",

            // Every UpdateCharacterData that sends a SaveSeq reads these columns; without them each one fails.
            ["SamsaraUpdates/AddProgressSaveSeq_2026-12-15.sql"] =
                "SELECT (SELECT COUNT(*) FROM information_schema.columns WHERE table_schema = 'public' " +
                "    AND table_name = 'characters' AND column_name IN ('progresssaveseq', 'progresssaveseqowner')) = 2",

            ["SamsaraUpdates/PartyFormCreateIntent_2026-11-26.sql"] =
                "SELECT to_regclass('public.partyformcreateintent') IS NOT NULL",

            ["SamsaraUpdates/PartyMutationRegistration_2026-11-26.sql"] =
                "SELECT to_regclass('public.partymutationregistration') IS NOT NULL " +
                "AND to_regclass('public.ix_partymutationregistration_current') IS NOT NULL",

            ["SamsaraUpdates/PartyMutationReceipts_2026-11-26.sql"] =
                "SELECT to_regclass('public.partymutationreceipt') IS NOT NULL",

            // Every custom character data save is an upsert on this index; without it each one fails.
            ["SamsaraUpdates/CustomCharacterDataUniqueField_2026-11-01.sql"] =
                "SELECT EXISTS (SELECT 1 FROM pg_indexes WHERE schemaname = 'public' AND indexname = 'ak_customcharacterdata_characterfield')",

            // The name check before a character insert is case-sensitive and races a concurrent create; this index is
            // what keeps names unique. The script renames existing clashes before building it.
            ["SamsaraUpdates/UniqueCharacterNames_2026-10-30.sql"] =
                "SELECT EXISTS (SELECT 1 FROM pg_indexes WHERE schemaname = 'public' AND indexname = 'ux_characters_customerguid_lowercharname')",

            // Both owner scripts also alter JoinTickets. If either table is missing, keep the scripts
            // that add its columns pending so the upgrade restores them after recreating the table.
            ["SamsaraUpdates/AddCharacterOwnerHandover_2026-10-22.sql"] =
                "SELECT COUNT(*) = 4 FROM information_schema.columns WHERE table_schema = 'public' AND (" +
                "    (table_name = 'characterowners' AND column_name IN ('lastconfirmedat', 'previousownertoken', 'previousowneruntil')) " +
                "    OR (table_name = 'jointickets' AND column_name = 'handoffownertoken'))",

            ["SamsaraUpdates/AddCharacterOwners_2026-10-22.sql"] =
                "SELECT to_regclass('public.characterowners') IS NOT NULL AND " +
                "    (SELECT COUNT(*) FROM information_schema.columns WHERE table_schema = 'public' " +
                "    AND table_name = 'jointickets' AND column_name IN ('claimedat', 'cancelledat')) = 2",

            ["SamsaraUpdates/AddJoinTickets_2026-10-21.sql"] =
                "SELECT to_regclass('public.jointickets') IS NOT NULL",

            ["SamsaraUpdates/AddQuestTable_2026-08-02.sql"] =
                "SELECT to_regclass('public.quest') IS NOT NULL",

            // Only the function bodies change. With the older ones, concurrent first Steam logins fail with 23505, and a
            // login refused by LoginGate has already deleted the account's live session.
            ["SamsaraUpdates/LoginLockAndSessionReplace_2026-11-01.sql"] =
                "SELECT EXISTS (SELECT 1 FROM pg_proc WHERE pronamespace = 'public'::regnamespace " +
                "    AND proname = 'steamloginandcreatesession' AND prosrc LIKE '%pg_advisory_xact_lock%') " +
                "AND NOT EXISTS (SELECT 1 FROM pg_proc WHERE pronamespace = 'public'::regnamespace " +
                "    AND proname IN ('playerloginandcreatesession', 'steamloginandcreatesession') " +
                "    AND prosrc ~* 'DELETE\\s+FROM\\s+UserSessions')"
        };

        private static bool IsInPlace(NpgsqlConnection connection, string check)
        {
            using var command = new NpgsqlCommand(check, connection);
            return (bool)command.ExecuteScalar();
        }

        private static bool HasExistingSchemaWithoutJournal(string connectionString)
        {
            using var connection = new NpgsqlConnection(connectionString);
            connection.Open();

            if (IsInPlace(connection, "SELECT to_regclass('public.schemaversions') IS NOT NULL"))
            {
                return false;
            }

            // PlayerShops indicates prior migrations. Older databases may have characters
            // already, while setup.sql creates an empty Characters table. Check for the
            // table separately so Postgres never tries to resolve a missing relation.
            return IsInPlace(connection, "SELECT to_regclass('public.playershops') IS NOT NULL")
                || (IsInPlace(connection, "SELECT to_regclass('public.characters') IS NOT NULL")
                    && IsInPlace(connection, "SELECT EXISTS (SELECT 1 FROM public.characters)"));
        }

        private static string GetArg(string[] args, string name)
        {
            int index = Array.IndexOf(args, name);
            return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
        }
    }
}
