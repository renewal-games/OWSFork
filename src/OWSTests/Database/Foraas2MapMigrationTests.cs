using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Dapper;
using Npgsql;
using OWSData.Models.Tables;
using OWSData.SQL;
using Xunit;

namespace OWSTests.Database
{
    /// <summary>
    /// A zone without a Maps row cannot be started: the join looks it up by ZoneName and gives up. L_Foraas2 had a row
    /// only in the live database, so AddForaas2Map_2026-12-31.sql adds it for every customer that has L_Foraas and leaves
    /// an existing row alone.
    /// </summary>
    public class Foraas2MapMigrationTests : IClassFixture<PostgresTestDatabases>
    {
        private const string MigrationScript = "SamsaraUpdates/AddForaas2Map_2026-12-31.sql";

        private readonly PostgresTestDatabases _databases;

        public Foraas2MapMigrationTests(PostgresTestDatabases databases)
        {
            _databases = databases;
        }

        [PostgresFact]
        public async Task Migration_AddsOneRow_WithTheSettingsOfForaas()
        {
            Guid customerGUID = Guid.NewGuid();
            await InsertMap(customerGUID, "L_Foraas", "L_Foraas", size: 3, softCap: 70, hardCap: 90, mode: 2, minutes: 7);

            await RunMigration();
            await RunMigration(); // idempotent

            // The join's own lookup, which throws on two rows.
            await using var connection = new NpgsqlConnection(_databases.ConnectionString(SchemaSource.Migrated));
            Maps added = await connection.QuerySingleOrDefaultAsync<Maps>(GenericQueries.GetMapByZoneName,
                new { CustomerGUID = customerGUID, ZoneName = "L_Foraas2" });

            Assert.NotNull(added);
            Assert.Equal("L_Foraas2", added.MapName);
            Assert.Equal((3, 3), ((int)added.Width, (int)added.Height));
            Assert.Equal((70, 90), (added.SoftPlayerCap, added.HardPlayerCap));
            Assert.Equal((2, 7), (added.MapMode, added.MinutesToShutdownAfterEmpty));
            Assert.Equal(2, (await StoredMaps(customerGUID)).Count);
        }

        [PostgresFact]
        public async Task Migration_LeavesAnExistingZoneUnchanged()
        {
            Guid customerGUID = Guid.NewGuid();
            await InsertMap(customerGUID, "L_Foraas", "L_Foraas", size: 1, softCap: 80, hardCap: 100, mode: 1, minutes: 5);
            // The zone name decides, not the map name.
            await InsertMap(customerGUID, "L_Foraas2_Test", "L_Foraas2", size: 4, softCap: 10, hardCap: 20, mode: 2, minutes: 30);
            List<string> before = await StoredMaps(customerGUID);

            await RunMigration();

            Assert.Equal(before, await StoredMaps(customerGUID));
        }

        [PostgresFact]
        public async Task Migration_SkipsACustomerWithoutForaas()
        {
            Guid customerGUID = Guid.NewGuid();
            await InsertMap(customerGUID, "L_MVP_2", "L_MVP_2", size: 1, softCap: 80, hardCap: 100, mode: 1, minutes: 5);
            List<string> before = await StoredMaps(customerGUID);

            await RunMigration();

            Assert.Equal(before, await StoredMaps(customerGUID));
        }

        private async Task RunMigration()
        {
            string script = await File.ReadAllTextAsync(Path.Combine(PostgresTestDatabases.FindRepoRoot(),
                "Databases", "Postgres", MigrationScript.Replace('/', Path.DirectorySeparatorChar)));
            await using var connection = new NpgsqlConnection(_databases.ConnectionString(SchemaSource.Migrated));
            await connection.ExecuteAsync(script);
        }

        private async Task InsertMap(Guid customerGUID, string mapName, string zoneName, int size, int softCap, int hardCap, int mode, int minutes)
        {
            await using var connection = new NpgsqlConnection(_databases.ConnectionString(SchemaSource.Migrated));
            await connection.ExecuteAsync(
                @"INSERT INTO Maps (CustomerGUID, MapName, ZoneName, Width, Height, SoftPlayerCap, HardPlayerCap, MapMode, MinutesToShutdownAfterEmpty)
                  VALUES (@CustomerGUID, @MapName, @ZoneName, @Size, @Size, @SoftCap, @HardCap, @Mode, @Minutes)",
                new { CustomerGUID = customerGUID, MapName = mapName, ZoneName = zoneName, Size = size, SoftCap = softCap, HardCap = hardCap, Mode = mode, Minutes = minutes });
        }

        /// <summary>Every Maps row of the customer with all its columns, as text.</summary>
        private async Task<List<string>> StoredMaps(Guid customerGUID)
        {
            await using var connection = new NpgsqlConnection(_databases.ConnectionString(SchemaSource.Migrated));
            return (await connection.QueryAsync<string>(
                "SELECT M::text FROM Maps M WHERE M.CustomerGUID = @CustomerGUID ORDER BY M.MapID",
                new { CustomerGUID = customerGUID })).ToList();
        }
    }
}
