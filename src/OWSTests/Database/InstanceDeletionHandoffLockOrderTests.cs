using System;
using System.Threading.Tasks;
using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using OWSData.Repositories.Implementations.Postgres;
using OWSShared.Options;
using Xunit;

namespace OWSTests.Database
{
    /// <summary>
    /// A handoff share-locks its destination instance and then rewrites the character's CharOnMapInstance rows. Every
    /// path that deletes instances must lock them before their memberships too, or a deletion overlapping a handoff
    /// holds the memberships the handoff waits on while waiting on the instance the handoff holds, and one aborts.
    /// </summary>
    public class InstanceDeletionHandoffLockOrderTests : IClassFixture<PostgresTestDatabases>
    {
        private const SchemaSource Source = SchemaSource.Migrated;
        private const int WorldServerID = 7;
        private const int SourceInstanceID = 1;
        private const int DestinationInstanceID = 2;

        private readonly PostgresTestDatabases _databases;

        public InstanceDeletionHandoffLockOrderTests(PostgresTestDatabases databases) => _databases = databases;

        [PostgresTheory]
        [InlineData("ShutDownWorldServer")]
        [InlineData("CleanUpInstances")]
        public async Task HandoffOverlappingInstanceDeletion_NeitherDeadlocksNorStrandsTheCharacter(string deletion)
        {
            Guid customerGUID = Guid.NewGuid();
            string connectionString = _databases.ConnectionString(Source);
            var key = new { CustomerGUID = customerGUID, Destination = DestinationInstanceID };

            await LiveMapInstanceSeed.SeedAsync(connectionString, customerGUID, DestinationInstanceID);
            await using var connection = new NpgsqlConnection(connectionString);
            if (deletion == "CleanUpInstances")
            {
                // CleanUpInstances reaps an instance whose server has not reported for over two minutes.
                await connection.ExecuteAsync(@"UPDATE MapInstances SET LastUpdateFromServer = NOW() - INTERVAL '10 minutes'
                    WHERE CustomerGUID = @CustomerGUID AND MapInstanceID = @Destination", key);
            }
            int characterID = await connection.ExecuteScalarAsync<int>(@"INSERT INTO Characters (CustomerGUID, CharName, MapName, X, Y, Z, ClassID)
                VALUES (@CustomerGUID, 'Joiner', 'OldZone', 0, 0, 0, 1) RETURNING CharacterID", key);
            // The source zone's membership and the join's reservation on the destination.
            await connection.ExecuteAsync(@"INSERT INTO CharOnMapInstance (CustomerGUID, CharacterID, MapInstanceID)
                VALUES (@CustomerGUID, @CharacterID, @SourceInstance), (@CustomerGUID, @CharacterID, @Destination)",
                new { CustomerGUID = customerGUID, CharacterID = characterID, SourceInstance = SourceInstanceID, Destination = DestinationInstanceID });

            var storage = Microsoft.Extensions.Options.Options.Create(new StorageOptions { OWSDBBackend = "postgres", OWSDBConnectionString = connectionString });

            // Park the deletion at the destination instance's row lock. It must not hold any membership lock while it waits.
            await using var holder = new NpgsqlConnection(connectionString);
            await holder.OpenAsync();
            await using var holding = await holder.BeginTransactionAsync();
            await holder.ExecuteAsync("SELECT 1 FROM MapInstances WHERE CustomerGUID = @CustomerGUID AND MapInstanceID = @Destination FOR SHARE", key, holding);

            Task deleting = deletion == "ShutDownWorldServer"
                ? Task.Run(() => new InstanceManagementRepository(storage).ShutDownWorldServer(customerGUID, WorldServerID))
                : Task.Run(() => new CharactersRepository(storage, NullLogger<CharactersRepository>.Instance).CleanUpInstances(customerGUID));
            await WaitUntilWaitingOnLock(connectionString, deleting);

            // The handoff's share lock is compatible with the holder's, and it needs nothing the parked deletion holds.
            Task<bool> handingOff = Task.Run(() => new CharactersRepository(storage, NullLogger<CharactersRepository>.Instance).AddCharacterToMapInstanceByCharName(customerGUID, "Joiner", DestinationInstanceID));
            bool handoffFinishedWhileDeletionWaited = await Task.WhenAny(handingOff, Task.Delay(TimeSpan.FromSeconds(10))) == handingOff;

            await holding.CommitAsync();
            Exception handoffError = await Record.ExceptionAsync(() => handingOff);
            Exception deletionError = await Record.ExceptionAsync(() => deleting);

            Assert.True(handoffFinishedWhileDeletionWaited, "The handoff waited on a lock the parked deletion held.");
            Assert.Null(handoffError);
            Assert.Null(deletionError);
            Assert.True(await handingOff);

            // The handoff landed first, then the deletion removed the instance and every membership on it.
            Assert.Equal(0, await connection.ExecuteScalarAsync<int>(
                "SELECT COUNT(*)::INT FROM MapInstances WHERE CustomerGUID = @CustomerGUID AND MapInstanceID = @Destination", key));
            Assert.Equal(0, await connection.ExecuteScalarAsync<int>(
                "SELECT COUNT(*)::INT FROM CharOnMapInstance WHERE CustomerGUID = @CustomerGUID AND MapInstanceID = @Destination", key));
            Assert.Equal(LiveMapInstanceSeed.ZoneName, await connection.QuerySingleAsync<string>(
                "SELECT MapName FROM Characters WHERE CustomerGUID = @CustomerGUID AND CharacterID = @CharacterID",
                new { CustomerGUID = customerGUID, CharacterID = characterID }));
        }

        [PostgresFact]
        public async Task ShutDownWorldServer_WaitsForAJoinAddingAnInstance_ThenRemovesIt()
        {
            Guid customerGUID = Guid.NewGuid();
            string connectionString = _databases.ConnectionString(Source);
            var key = new { CustomerGUID = customerGUID, Destination = DestinationInstanceID, WorldServerID };
            var storage = Microsoft.Extensions.Options.Options.Create(new StorageOptions { OWSDBBackend = "postgres", OWSDBConnectionString = connectionString });

            // A join that has added an instance and its reservation but not committed: no row lock of the shutdown can see it.
            await using var join = new NpgsqlConnection(connectionString);
            await join.OpenAsync();
            await using var joining = await join.BeginTransactionAsync();
            await join.ExecuteAsync(OWSData.SQL.PostgresQueries.AcquireMapAllocationLock, key, joining);
            await join.ExecuteAsync(@"INSERT INTO MapInstances (CustomerGUID, MapInstanceID, WorldServerID, MapID, Port, Status, LastUpdateFromServer)
                VALUES (@CustomerGUID, @Destination, @WorldServerID, 1, 7777, 1, NOW());
                INSERT INTO CharOnMapInstance (CustomerGUID, CharacterID, MapInstanceID) VALUES (@CustomerGUID, 1, @Destination)", key, joining);

            Task deleting = Task.Run(() => new InstanceManagementRepository(storage).ShutDownWorldServer(customerGUID, WorldServerID));
            await WaitUntilWaitingOnLock(connectionString, deleting);
            await joining.CommitAsync();
            await deleting;

            await using var connection = new NpgsqlConnection(connectionString);
            Assert.Equal(0, await connection.ExecuteScalarAsync<int>(
                "SELECT COUNT(*)::INT FROM MapInstances WHERE CustomerGUID = @CustomerGUID", key));
            Assert.Equal(0, await connection.ExecuteScalarAsync<int>(
                "SELECT COUNT(*)::INT FROM CharOnMapInstance WHERE CustomerGUID = @CustomerGUID", key));
        }

        // Each test class has its own databases and runs its tests one at a time, so only the parked deletion waits here.
        private static async Task WaitUntilWaitingOnLock(string connectionString, Task deleting)
        {
            await using var connection = new NpgsqlConnection(connectionString);
            for (int attempt = 0; attempt < 200; attempt++)
            {
                Assert.False(deleting.IsCompleted, "The deletion finished without waiting on the other transaction.");
                int waiting = await connection.ExecuteScalarAsync<int>(@"SELECT COUNT(*)::INT FROM pg_stat_activity
                    WHERE datname = current_database() AND wait_event_type = 'Lock'");
                if (waiting >= 1)
                {
                    return;
                }
                await Task.Delay(50);
            }
            throw new TimeoutException("The deletion never waited on the other transaction's lock.");
        }
    }
}
