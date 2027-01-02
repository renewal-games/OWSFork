using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Dapper;
using Npgsql;
using OWSData.Models.Composites;
using OWSData.Models.StoredProcs;
using OWSData.Repositories.Implementations.Postgres;
using OWSShared.Options;
using Xunit;

namespace OWSTests.Database
{
    /// <summary>
    /// The inventory and currency saves re-check the owner token inside their own transaction, after locking the character
    /// row. The controller's check runs earlier on another connection, so a claim that commits between the two used to let
    /// the replaced zone server overwrite the new owner's bag. CharacterOwners exists only in the migrated schema.
    /// </summary>
    public class InventoryOwnerTokenTests : IClassFixture<PostgresTestDatabases>
    {
        private const int MapInstanceID = 1;

        private readonly PostgresTestDatabases _databases;

        public InventoryOwnerTokenTests(PostgresTestDatabases databases)
        {
            _databases = databases;
        }

        [PostgresTheory]
        [InlineData(SchemaSource.Migrated)]
        public async Task OldOwnerSave_AfterClaimPastHandover_IsRefusedAndBagKept(SchemaSource source)
        {
            Guid customerGUID = Guid.NewGuid();
            await SeedCharacterWithItem(source, customerGUID, "Handoff", "NewOwnersSword");
            Guid oldToken = (await Owners(source).ClaimByName(customerGUID, "Handoff", MapInstanceID)).OwnerToken;

            // The controller's check passes for the old zone server...
            Assert.False(await Owners(source).IsStaleOwnerWrite(customerGUID, "Handoff", oldToken));

            // ...then the character moves on and the handover window runs out before the save reaches the database.
            ClaimCharacterResult claim = await Owners(source).ClaimByName(customerGUID, "Handoff", MapInstanceID + 1);
            Assert.True(claim.Success);
            await Execute(source, @"UPDATE CharacterOwners SET PreviousOwnerUntil = NOW() - INTERVAL '1 second'
                WHERE CustomerGUID = @CustomerGUID", new { CustomerGUID = customerGUID });

            UpdateCharacterInventoryResponse result = await Characters(source).UpdateCharacterInventory(customerGUID, "Handoff",
                Bag("OldOwnersJunk"), oldToken);

            Assert.False(result.Success);
            Assert.Equal("stale_owner", result.ReasonCode);
            Assert.Equal(new[] { "NewOwnersSword" }, await BagItems(source, customerGUID, "Handoff"));
        }

        [PostgresTheory]
        [InlineData(SchemaSource.Migrated)]
        public async Task OldOwnerSave_WaitingOnTheRowLockWhileAClaimCommits_IsRefused(SchemaSource source)
        {
            Guid customerGUID = Guid.NewGuid();
            await SeedCharacterWithItem(source, customerGUID, "Racer", "NewOwnersSword");
            Guid oldToken = (await Owners(source).ClaimByName(customerGUID, "Racer", MapInstanceID)).OwnerToken;

            // A claim in flight: it holds the character row lock, as SetOwner does, and replaces the owner outright.
            await using var claimConnection = new NpgsqlConnection(_databases.ConnectionString(source));
            await claimConnection.OpenAsync();
            await using NpgsqlTransaction claimTx = await claimConnection.BeginTransactionAsync();
            await claimConnection.ExecuteAsync(@"SELECT CharacterID FROM Characters
                WHERE CustomerGUID = @CustomerGUID AND CharName = 'Racer' FOR UPDATE", new { CustomerGUID = customerGUID }, claimTx);
            await claimConnection.ExecuteAsync(@"UPDATE CharacterOwners SET OwnerToken = @NewToken, PreviousOwnerToken = NULL,
                PreviousOwnerUntil = NULL WHERE CustomerGUID = @CustomerGUID",
                new { CustomerGUID = customerGUID, NewToken = Guid.NewGuid() }, claimTx);

            Task<UpdateCharacterInventoryResponse> save = Characters(source).UpdateCharacterInventory(customerGUID, "Racer",
                Bag("OldOwnersJunk"), oldToken);
            await WaitUntilBlockedOnLock(source, save);

            await claimTx.CommitAsync();
            UpdateCharacterInventoryResponse result = await save;

            Assert.False(result.Success);
            Assert.Equal("stale_owner", result.ReasonCode);
            Assert.Equal(new[] { "NewOwnersSword" }, await BagItems(source, customerGUID, "Racer"));
        }

        [PostgresTheory]
        [InlineData(SchemaSource.Migrated)]
        public async Task ReplacedOwnerSave_WaitingOnTheRowLockWhileTheHandoverEnds_IsRefused(SchemaSource source)
        {
            Guid customerGUID = Guid.NewGuid();
            await SeedCharacterWithItem(source, customerGUID, "Waiter", "NewOwnersSword");
            Guid oldToken = (await Owners(source).ClaimByName(customerGUID, "Waiter", MapInstanceID)).OwnerToken;
            Assert.True((await Owners(source).ClaimByName(customerGUID, "Waiter", MapInstanceID + 1)).HandoverSeconds > 0);

            // Another transaction (a shop purchase, say) holds the character row when the replaced owner's save arrives.
            await using var lockConnection = new NpgsqlConnection(_databases.ConnectionString(source));
            await lockConnection.OpenAsync();
            await using NpgsqlTransaction lockTx = await lockConnection.BeginTransactionAsync();
            await lockConnection.ExecuteAsync(@"SELECT CharacterID FROM Characters
                WHERE CustomerGUID = @CustomerGUID AND CharName = 'Waiter' FOR UPDATE", new { CustomerGUID = customerGUID }, lockTx);

            Task<UpdateCharacterInventoryResponse> save = Characters(source).UpdateCharacterInventory(customerGUID, "Waiter",
                Bag("OldOwnersJunk"), oldToken);
            await WaitUntilBlockedOnLock(source, save);
            await EndHandoverWhileTheSaveWaits(source, customerGUID);

            await lockTx.RollbackAsync();
            UpdateCharacterInventoryResponse result = await save;

            Assert.False(result.Success);
            Assert.Equal("stale_owner", result.ReasonCode);
            Assert.Equal(new[] { "NewOwnersSword" }, await BagItems(source, customerGUID, "Waiter"));
        }

        [PostgresTheory]
        [InlineData(SchemaSource.Migrated)]
        public async Task ReplacedOwnerSave_DuringHandover_StillLands(SchemaSource source)
        {
            Guid customerGUID = Guid.NewGuid();
            await SeedCharacterWithItem(source, customerGUID, "Traveller", "Sword");
            Guid oldToken = (await Owners(source).ClaimByName(customerGUID, "Traveller", MapInstanceID)).OwnerToken;
            ClaimCharacterResult claim = await Owners(source).ClaimByName(customerGUID, "Traveller", MapInstanceID + 1);
            Assert.True(claim.HandoverSeconds > 0);

            UpdateCharacterInventoryResponse oldSave = await Characters(source).UpdateCharacterInventory(customerGUID, "Traveller",
                Bag("LastSecondLoot"), oldToken);
            Assert.True(oldSave.Success, oldSave.ReasonCode);
            Assert.Equal(new[] { "LastSecondLoot" }, await BagItems(source, customerGUID, "Traveller"));

            UpdateCharacterInventoryResponse newSave = await Characters(source).UpdateCharacterInventory(customerGUID, "Traveller",
                Bag("Shield"), claim.OwnerToken);
            Assert.True(newSave.Success, newSave.ReasonCode);
            Assert.Equal(new[] { "Shield" }, await BagItems(source, customerGUID, "Traveller"));
        }

        [PostgresTheory]
        [InlineData(SchemaSource.Migrated)]
        public async Task UnclaimedCharacter_TokenlessSaveStillLands(SchemaSource source)
        {
            Guid customerGUID = Guid.NewGuid();
            await SeedCharacterWithItem(source, customerGUID, "Legacy", "Sword");

            UpdateCharacterInventoryResponse result = await Characters(source).UpdateCharacterInventory(customerGUID, "Legacy",
                Bag("Shield"), null);

            Assert.True(result.Success, result.ReasonCode);
            Assert.Equal(new[] { "Shield" }, await BagItems(source, customerGUID, "Legacy"));
        }

        [PostgresTheory]
        [InlineData(SchemaSource.Migrated)]
        public async Task OldOwnerCurrencySave_AfterClaimPastHandover_IsRefusedAndGoldKept(SchemaSource source)
        {
            Guid customerGUID = Guid.NewGuid();
            await SeedCharacterWithItem(source, customerGUID, "OldPurse", "Sword");
            Guid oldToken = (await Owners(source).ClaimByName(customerGUID, "OldPurse", MapInstanceID)).OwnerToken;

            // The controller's check passes for the old zone server...
            Assert.False(await Owners(source).IsStaleOwnerWrite(customerGUID, "OldPurse", oldToken));

            // ...then the character moves on and the handover window runs out before the save reaches the database.
            ClaimCharacterResult claim = await Owners(source).ClaimByName(customerGUID, "OldPurse", MapInstanceID + 1);
            Assert.True(claim.Success);
            await Execute(source, @"UPDATE CharacterOwners SET PreviousOwnerUntil = NOW() - INTERVAL '1 second'
                WHERE CustomerGUID = @CustomerGUID", new { CustomerGUID = customerGUID });

            UpdateCharacterCurrencyResponse result = await Characters(source).UpdateCharacterCurrency(customerGUID, "OldPurse", 500, oldToken);

            Assert.False(result.Success);
            Assert.Equal("stale_owner", result.ReasonCode);
            Assert.Equal(0, await StoredGold(source, customerGUID, "OldPurse"));
        }

        [PostgresTheory]
        [InlineData(SchemaSource.Migrated)]
        public async Task CurrencySave_FromReplacedOwnerDuringHandoverAndFromCurrentOwner_Lands(SchemaSource source)
        {
            Guid customerGUID = Guid.NewGuid();
            await SeedCharacterWithItem(source, customerGUID, "Purse", "Sword");
            Guid oldToken = (await Owners(source).ClaimByName(customerGUID, "Purse", MapInstanceID)).OwnerToken;
            ClaimCharacterResult claim = await Owners(source).ClaimByName(customerGUID, "Purse", MapInstanceID + 1);
            Assert.True(claim.HandoverSeconds > 0);

            UpdateCharacterCurrencyResponse oldSave = await Characters(source).UpdateCharacterCurrency(customerGUID, "Purse", 100, oldToken);
            Assert.True(oldSave.Success, oldSave.ReasonCode);
            Assert.Equal(100, await StoredGold(source, customerGUID, "Purse"));

            UpdateCharacterCurrencyResponse newSave = await Characters(source).UpdateCharacterCurrency(customerGUID, "Purse", 200, claim.OwnerToken);
            Assert.True(newSave.Success, newSave.ReasonCode);
            Assert.Equal(200, await StoredGold(source, customerGUID, "Purse"));
        }

        [PostgresTheory]
        [InlineData(SchemaSource.Migrated)]
        public async Task UnclaimedCharacter_TokenlessCurrencySaveStillLands(SchemaSource source)
        {
            Guid customerGUID = Guid.NewGuid();
            await SeedCharacterWithItem(source, customerGUID, "LegacyPurse", "Sword");

            UpdateCharacterCurrencyResponse result = await Characters(source).UpdateCharacterCurrency(customerGUID, "LegacyPurse", 300, null);

            Assert.True(result.Success, result.ReasonCode);
            Assert.Equal(300, await StoredGold(source, customerGUID, "LegacyPurse"));
        }

        private async Task<int> StoredGold(SchemaSource source, Guid customerGUID, string charName)
        {
            await using var connection = new NpgsqlConnection(_databases.ConnectionString(source));
            return await connection.QuerySingleAsync<int>(
                "SELECT Gold FROM Characters WHERE CustomerGUID = @CustomerGUID AND CharName = @CharName",
                new { CustomerGUID = customerGUID, CharName = charName });
        }

        private static List<UpdateCharacterInventory> Bag(string item) =>
            new() { new UpdateCharacterInventory { ItemIDTag = item, Quantity = 1, InSlotNumber = 0 } };

        private StorageOptions Storage(SchemaSource source) =>
            new() { OWSDBBackend = "postgres", OWSDBConnectionString = _databases.ConnectionString(source) };

        private CharactersRepository Characters(SchemaSource source) => new(Microsoft.Extensions.Options.Options.Create(Storage(source)), Microsoft.Extensions.Logging.Abstractions.NullLogger<CharactersRepository>.Instance);

        private CharacterOwnersRepository Owners(SchemaSource source) => new(Microsoft.Extensions.Options.Options.Create(Storage(source)));

        private async Task Execute(SchemaSource source, string sql, object parameters)
        {
            await using var connection = new NpgsqlConnection(_databases.ConnectionString(source));
            await connection.ExecuteAsync(sql, parameters);
        }

        // Ends the running handover now, while the save waits on the row lock, and checks the save's transaction began
        // before that. NOW() inside the save is its transaction start, so this is the case it let through.
        private async Task EndHandoverWhileTheSaveWaits(SchemaSource source, Guid customerGUID)
        {
            await using var connection = new NpgsqlConnection(_databases.ConnectionString(source));
            bool saveBeganDuringHandover = await connection.QuerySingleAsync<bool>(@"WITH Ended AS (
                    UPDATE CharacterOwners SET PreviousOwnerUntil = clock_timestamp()
                    WHERE CustomerGUID = @CustomerGUID AND PreviousOwnerUntil > clock_timestamp()
                    RETURNING PreviousOwnerUntil)
                SELECT COALESCE((SELECT xact_start FROM pg_stat_activity
                    WHERE datname = current_database() AND wait_event_type = 'Lock') < (SELECT PreviousOwnerUntil FROM Ended), false)",
                new { CustomerGUID = customerGUID });
            Assert.True(saveBeganDuringHandover, "The save's transaction must begin while the handover is still running.");
        }

        // The save must reach the row lock before the claim commits, or the test proves nothing about the race.
        private async Task WaitUntilBlockedOnLock(SchemaSource source, Task save)
        {
            await using var connection = new NpgsqlConnection(_databases.ConnectionString(source));
            for (int attempt = 0; attempt < 200; attempt++)
            {
                Assert.False(save.IsCompleted, "The save finished while the claim still held the character row lock.");
                bool blocked = await connection.ExecuteScalarAsync<bool>(@"SELECT EXISTS (SELECT 1 FROM pg_stat_activity
                    WHERE datname = current_database() AND wait_event_type = 'Lock' AND query ILIKE '%FOR UPDATE%')");
                if (blocked)
                {
                    return;
                }
                await Task.Delay(50);
            }
            throw new TimeoutException("The save never blocked on the character row lock.");
        }

        [PostgresTheory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Logout_AfterControllerCheck_PreservesDestination(bool claimDestination)
        {
            const SchemaSource source = SchemaSource.Migrated;
            Guid customerGUID = Guid.NewGuid();
            const string name = "LogoutRace";
            await SeedCharacterWithItem(source, customerGUID, name, "Sword");
            var owners = Owners(source);
            Guid token = (await owners.ClaimByName(customerGUID, name, MapInstanceID)).OwnerToken;
            await Execute(source, @"INSERT INTO CharOnMapInstance (CustomerGUID, CharacterID, MapInstanceID)
                SELECT CustomerGUID, CharacterID, @MapInstanceID FROM Characters WHERE CustomerGUID = @CustomerGUID",
                new { CustomerGUID = customerGUID, MapInstanceID });

            // The strict controller check succeeds. Pause before invoking the handler while the join proceeds.
            Assert.False(await owners.IsStaleOwnerWrite(customerGUID, name, token, allowPreviousOwner: false));
            await Execute(source, @"INSERT INTO CharOnMapInstance (CustomerGUID, CharacterID, MapInstanceID)
                SELECT CustomerGUID, CharacterID, @Destination FROM Characters WHERE CustomerGUID = @CustomerGUID",
                new { CustomerGUID = customerGUID, Destination = MapInstanceID + 1 });
            Guid expectedToken = token;
            if (claimDestination)
            {
                await LiveMapInstanceSeed.SeedAsync(_databases.ConnectionString(source), customerGUID, MapInstanceID + 1);
                Assert.True(await Characters(source).AddCharacterToMapInstanceByCharName(customerGUID, name, MapInstanceID + 1));
                var claim = await owners.ClaimByName(customerGUID, name, MapInstanceID + 1);
                Assert.True(claim.Success, claim.ErrorMessage);
                Assert.True(claim.HandoverSeconds > 0); // Previous owners must be refused even during handover.
                expectedToken = claim.OwnerToken;
            }

            var request = new OWSCharacterPersistence.Requests.Characters.PlayerLogoutRequest
                { CharacterName = name, OwnerToken = token };
            request.SetData(Characters(source), new OWSShared.Implementations.HeaderCustomerGUID { CustomerGUID = customerGUID });
            var result = await request.Handle();
            Assert.Equal(!claimDestination, result.Success);
            Assert.Equal(claimDestination ? "stale_owner" : "", result.ErrorMessage);

            await using var connection = new NpgsqlConnection(_databases.ConnectionString(source));
            Assert.Equal(new[] { MapInstanceID + 1 }, (await connection.QueryAsync<int>(
                "SELECT MapInstanceID FROM CharOnMapInstance WHERE CustomerGUID = @CustomerGUID ORDER BY MapInstanceID",
                new { CustomerGUID = customerGUID })).ToArray());
            Assert.Equal(expectedToken, await connection.ExecuteScalarAsync<Guid>(
                "SELECT OwnerToken FROM CharacterOwners WHERE CustomerGUID = @CustomerGUID", new { CustomerGUID = customerGUID }));
            Assert.Equal(claimDestination, await connection.ExecuteScalarAsync<bool>(
                "SELECT LastConfirmedAt IS NOT NULL FROM CharacterOwners WHERE CustomerGUID = @CustomerGUID", new { CustomerGUID = customerGUID }));
        }

        [PostgresTheory]
        [InlineData(SchemaSource.Migrated)]
        public async Task Logout_WaitingOnCharacterLock_RechecksCommittedOwner(SchemaSource source)
        {
            Guid customerGUID = Guid.NewGuid();
            const string name = "LogoutLock";
            await SeedCharacterWithItem(source, customerGUID, name, "Sword");
            Guid token = (await Owners(source).ClaimByName(customerGUID, name, MapInstanceID)).OwnerToken;
            await using var connection = new NpgsqlConnection(_databases.ConnectionString(source));
            await connection.OpenAsync();
            await using var tx = await connection.BeginTransactionAsync();
            await connection.ExecuteAsync("SELECT CharacterID FROM Characters WHERE CustomerGUID = @CustomerGUID FOR UPDATE",
                new { CustomerGUID = customerGUID }, tx);
            Guid destinationToken = Guid.NewGuid();
            await connection.ExecuteAsync(@"UPDATE CharacterOwners SET OwnerToken = @Token, MapInstanceID = 2
                WHERE CustomerGUID = @CustomerGUID;
                INSERT INTO CharOnMapInstance (CustomerGUID, CharacterID, MapInstanceID)
                SELECT CustomerGUID, CharacterID, 2 FROM Characters WHERE CustomerGUID = @CustomerGUID",
                new { CustomerGUID = customerGUID, Token = destinationToken }, tx);
            Task<bool> logout = Characters(source).PlayerLogout(customerGUID, name, token);
            await WaitUntilBlockedOnLock(source, logout);
            await tx.CommitAsync();
            Assert.False(await logout);
            Assert.Equal(1, await connection.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) FROM CharOnMapInstance WHERE CustomerGUID = @CustomerGUID", new { CustomerGUID = customerGUID }));
            Assert.Equal(destinationToken, await connection.ExecuteScalarAsync<Guid>(
                "SELECT OwnerToken FROM CharacterOwners WHERE CustomerGUID = @CustomerGUID", new { CustomerGUID = customerGUID }));
        }

        [PostgresFact]
        public async Task Logout_MissingTokenCannotDeleteOwnedMembership_UnknownNameIsANoop()
        {
            const SchemaSource source = SchemaSource.Migrated;
            Guid customerGUID = Guid.NewGuid();
            const string name = "TokenlessLogout";
            await SeedCharacterWithItem(source, customerGUID, name, "Sword");
            Guid token = (await Owners(source).ClaimByName(customerGUID, name, MapInstanceID)).OwnerToken;
            await Execute(source, @"INSERT INTO CharOnMapInstance (CustomerGUID, CharacterID, MapInstanceID)
                SELECT CustomerGUID, CharacterID, @MapInstanceID FROM Characters WHERE CustomerGUID = @CustomerGUID",
                new { CustomerGUID = customerGUID, MapInstanceID });
            Assert.False(await Characters(source).PlayerLogout(customerGUID, name));
            Assert.True(await Characters(source).PlayerLogout(customerGUID, "Unknown", token));
            Assert.True(await Characters(source).PlayerLogout(customerGUID, name, token));
            Assert.True(await Characters(source).PlayerLogout(customerGUID, name, token)); // Retry is harmless.
            await using var connection = new NpgsqlConnection(_databases.ConnectionString(source));
            Assert.Equal(0, await connection.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) FROM CharOnMapInstance WHERE CustomerGUID = @CustomerGUID", new { CustomerGUID = customerGUID }));
            Assert.False(await connection.ExecuteScalarAsync<bool>(
                "SELECT LastConfirmedAt IS NOT NULL FROM CharacterOwners WHERE CustomerGUID = @CustomerGUID", new { CustomerGUID = customerGUID }));
        }

        private async Task<string[]> BagItems(SchemaSource source, Guid customerGUID, string charName)
        {
            await using var connection = new NpgsqlConnection(_databases.ConnectionString(source));
            IEnumerable<string> items = await connection.QueryAsync<string>(@"SELECT CII.ItemIDTag FROM CharInventoryItems CII
                JOIN CharInventory CI ON CI.CustomerGUID = CII.CustomerGUID AND CI.CharInventoryID = CII.CharInventoryID
                JOIN Characters C ON C.CustomerGUID = CI.CustomerGUID AND C.CharacterID = CI.CharacterID
                WHERE C.CustomerGUID = @CustomerGUID AND C.CharName = @CharName ORDER BY CII.ItemIDTag",
                new { CustomerGUID = customerGUID, CharName = charName });
            return items.ToArray();
        }

        private async Task SeedCharacterWithItem(SchemaSource source, Guid customerGUID, string charName, string item)
        {
            await using var connection = new NpgsqlConnection(_databases.ConnectionString(source));
            int classID = await connection.QuerySingleAsync<int>(
                @"INSERT INTO Class (CustomerGUID, ClassName, StartingMapName, X, Y, Z)
                  VALUES (@CustomerGUID, 'TestClass', 'TestMap', 0, 0, 0)
                  RETURNING ClassID",
                new { CustomerGUID = customerGUID });
            int characterID = await connection.QuerySingleAsync<int>(
                @"INSERT INTO Characters (CustomerGUID, CharName, X, Y, Z, ClassID)
                  VALUES (@CustomerGUID, @CharName, 0, 0, 0, @ClassID)
                  RETURNING CharacterID",
                new { CustomerGUID = customerGUID, CharName = charName, ClassID = classID });
            int inventoryID = await connection.QuerySingleAsync<int>(
                @"INSERT INTO CharInventory (CustomerGUID, CharacterID, InventoryName, InventorySize)
                  VALUES (@CustomerGUID, @CharacterID, 'Bag', 16)
                  RETURNING CharInventoryID",
                new { CustomerGUID = customerGUID, CharacterID = characterID });
            await connection.ExecuteAsync(
                @"INSERT INTO CharInventoryItems (CustomerGUID, CharInventoryID, ItemIDTag, Quantity, InSlotNumber)
                  VALUES (@CustomerGUID, @CharInventoryID, @Item, 1, 0)",
                new { CustomerGUID = customerGUID, CharInventoryID = inventoryID, Item = item });
        }
    }
}
