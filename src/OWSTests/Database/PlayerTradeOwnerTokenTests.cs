using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Dapper;
using Npgsql;
using OWSCharacterPersistence.Requests.PlayerShops;
using OWSData.Models.Composites;
using OWSData.Models.StoredProcs;
using OWSData.Repositories.Implementations.Postgres;
using OWSShared.Implementations;
using OWSShared.Options;
using Xunit;

namespace OWSTests.Database
{
    /// <summary>
    /// PlayerTrade and VendorTrade re-check each owner token after locking the corresponding Characters row
    /// (InventoryOwnerTokenTests). The controller's check runs earlier, so a claim that commits in between must stop the trade.
    /// </summary>
    public class PlayerTradeOwnerTokenTests : IClassFixture<PostgresTestDatabases>
    {
        private const int MapInstanceID = 1;
        private const int StartingGold = 1000;
        private const int JuriGiven = 100;

        private readonly PostgresTestDatabases _databases;

        public PlayerTradeOwnerTokenTests(PostgresTestDatabases databases) => _databases = databases;

        private string ConnectionString => _databases.ConnectionString(SchemaSource.Migrated);

        [PostgresFact]
        public async Task Trade_WaitingOnTheRowLockWhileAClaimCommits_IsRefusedAndNothingMoves()
        {
            Guid customerGUID = Guid.NewGuid();
            (int first, int second) = await SeedTraders(customerGUID);
            Guid firstToken = (await Owners().ClaimByName(customerGUID, "TraderA", MapInstanceID)).OwnerToken;
            Guid secondToken = (await Owners().ClaimByName(customerGUID, "TraderB", MapInstanceID)).OwnerToken;

            // The controller's checks pass for both sides...
            Assert.False(await Owners().IsStaleOwnerWrite(customerGUID, first, firstToken));
            Assert.False(await Owners().IsStaleOwnerWrite(customerGUID, second, secondToken));

            // ...then a claim with no handover (a relog) replaces the second side's owner while it holds that row.
            await using var claimConnection = new NpgsqlConnection(ConnectionString);
            await claimConnection.OpenAsync();
            await using NpgsqlTransaction claimTx = await claimConnection.BeginTransactionAsync();
            await claimConnection.ExecuteAsync(@"SELECT CharacterID FROM Characters
                WHERE CustomerGUID = @CustomerGUID AND CharacterID = @CharacterID FOR UPDATE",
                new { CustomerGUID = customerGUID, CharacterID = second }, claimTx);
            await claimConnection.ExecuteAsync(@"UPDATE CharacterOwners SET OwnerToken = @NewToken, PreviousOwnerToken = NULL,
                PreviousOwnerUntil = NULL WHERE CustomerGUID = @CustomerGUID AND CharacterID = @CharacterID",
                new { CustomerGUID = customerGUID, CharacterID = second, NewToken = Guid.NewGuid() }, claimTx);

            Task<PlayerTradeResult> trade = Shops().PlayerTrade(customerGUID, Swap(first, firstToken, second, secondToken));
            await WaitUntilBlockedOnLock(trade);

            await claimTx.CommitAsync();
            PlayerTradeResult result = await trade;

            Assert.False(result.Success);
            Assert.Equal("stale_owner", result.ReasonCode);
            Assert.Equal((StartingGold, 0L, "Sword"), await Stored(customerGUID, first));
            Assert.Equal((StartingGold, 0L, "Bow"), await Stored(customerGUID, second));
        }

        [PostgresFact]
        public async Task Trade_WithCurrentOwners_Commits()
        {
            Guid customerGUID = Guid.NewGuid();
            (int first, int second) = await SeedTraders(customerGUID);
            Guid firstToken = (await Owners().ClaimByName(customerGUID, "TraderA", MapInstanceID)).OwnerToken;
            Guid secondToken = (await Owners().ClaimByName(customerGUID, "TraderB", MapInstanceID)).OwnerToken;

            PlayerTradeResult result = await Shops().PlayerTrade(customerGUID, Swap(first, firstToken, second, secondToken));

            Assert.True(result.Success, result.ReasonCode);
            Assert.Equal((StartingGold - JuriGiven, 1L, "Bow"), await Stored(customerGUID, first));
            Assert.Equal((StartingGold + JuriGiven, 1L, "Sword"), await Stored(customerGUID, second));
        }

        [PostgresTheory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task VendorTrade_OwnerLosesWriteAccessWhileWaitingForLock_NothingMoves(bool handoverEnds)
        {
            Guid customerGUID = Guid.NewGuid();
            (int first, _) = await SeedTraders(customerGUID);
            Guid token = (await Owners().ClaimByName(customerGUID, "TraderA", MapInstanceID)).OwnerToken;
            if (handoverEnds)
                Assert.True((await Owners().ClaimByName(customerGUID, "TraderA", MapInstanceID + 1)).HandoverSeconds > 0);

            Assert.False(await Owners().IsStaleOwnerWrite(customerGUID, first, token));
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var tx = await connection.BeginTransactionAsync();
            var key = new { CustomerGUID = customerGUID, CharacterID = first };
            await connection.ExecuteAsync(@"SELECT CharacterID FROM Characters
                WHERE CustomerGUID = @CustomerGUID AND CharacterID = @CharacterID FOR UPDATE", key, tx);

            Task<VendorTradeResult> trade = BuyFromVendor(customerGUID, first, token);
            await WaitUntilBlockedOnLock(trade);

            // End the handover or commit a new claim without one. Neither changes EconomyRevision.
            if (handoverEnds)
                await connection.ExecuteAsync(@"UPDATE CharacterOwners SET PreviousOwnerUntil = clock_timestamp()
                    WHERE CustomerGUID = @CustomerGUID AND CharacterID = @CharacterID", key, tx);
            else
                await connection.ExecuteAsync(@"UPDATE CharacterOwners SET OwnerToken = @NewToken,
                    PreviousOwnerToken = NULL, PreviousOwnerUntil = NULL
                    WHERE CustomerGUID = @CustomerGUID AND CharacterID = @CharacterID",
                    new { key.CustomerGUID, key.CharacterID, NewToken = Guid.NewGuid() }, tx);
            await tx.CommitAsync();

            VendorTradeResult result = await trade;
            Assert.False(result.Success);
            Assert.Equal("stale_owner", result.ReasonCode);
            Assert.Equal((StartingGold, 0L, "Sword"), await Stored(customerGUID, first));
        }

        [PostgresTheory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task VendorTrade_CurrentOwnerOrPreviousOwnerDuringHandover_Commits(bool duringHandover)
        {
            Guid customerGUID = Guid.NewGuid();
            (int first, _) = await SeedTraders(customerGUID);
            Guid token = (await Owners().ClaimByName(customerGUID, "TraderA", MapInstanceID)).OwnerToken;
            if (duringHandover)
                Assert.True((await Owners().ClaimByName(customerGUID, "TraderA", MapInstanceID + 1)).HandoverSeconds > 0);

            VendorTradeResult result = await BuyFromVendor(customerGUID, first, token);

            Assert.True(result.Success, result.ReasonCode);
            Assert.Equal((StartingGold - JuriGiven, 1L, "Bow"), await Stored(customerGUID, first));
        }

        private Task<VendorTradeResult> BuyFromVendor(Guid customerGUID, int characterID, Guid ownerToken)
        {
            var request = new VendorTradeRequest
            {
                OwnerToken = ownerToken,
                Input = new VendorTradeInput
                {
                    OperationId = Guid.NewGuid(), CharacterID = characterID, ExpectedRevision = 0,
                    BuyGoldTotal = JuriGiven, PostTradeInventory = Bag("Bow")
                }
            };
            request.SetData(Shops(), new HeaderCustomerGUID { CustomerGUID = customerGUID });
            return request.Handle();
        }

        // The first side gives its sword and some juri for the second side's bow.
        private static PlayerTradeInput Swap(int first, Guid firstToken, int second, Guid secondToken) => new()
        {
            OperationId = Guid.NewGuid(),
            First = new PlayerTradeSide
            {
                CharacterID = first, ExpectedRevision = 0, OwnerToken = firstToken, JuriGiven = JuriGiven,
                PostTradeInventory = Bag("Bow")
            },
            Second = new PlayerTradeSide
            {
                CharacterID = second, ExpectedRevision = 0, OwnerToken = secondToken, JuriGiven = 0,
                PostTradeInventory = Bag("Sword")
            }
        };

        private static List<UpdateCharacterInventory> Bag(string item) =>
            new() { new UpdateCharacterInventory { ItemIDTag = item, Quantity = 1, InSlotNumber = 0 } };

        private StorageOptions Storage() => new() { OWSDBBackend = "postgres", OWSDBConnectionString = ConnectionString };

        private CharacterOwnersRepository Owners() => new(Microsoft.Extensions.Options.Options.Create(Storage()));

        private PlayerShopsRepository Shops() => new(Microsoft.Extensions.Options.Options.Create(Storage()));

        private async Task<(int Gold, long Revision, string Item)> Stored(Guid customerGUID, int characterID)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            var key = new { CustomerGUID = customerGUID, CharacterID = characterID };
            int gold = await connection.QuerySingleAsync<int>(
                "SELECT Gold FROM Characters WHERE CustomerGUID = @CustomerGUID AND CharacterID = @CharacterID", key);
            long revision = await connection.QuerySingleAsync<long>(
                "SELECT EconomyRevision FROM Characters WHERE CustomerGUID = @CustomerGUID AND CharacterID = @CharacterID", key);
            IEnumerable<string> items = await connection.QueryAsync<string>(@"SELECT CII.ItemIDTag FROM CharInventoryItems CII
                JOIN CharInventory CI ON CI.CustomerGUID = CII.CustomerGUID AND CI.CharInventoryID = CII.CharInventoryID
                WHERE CI.CustomerGUID = @CustomerGUID AND CI.CharacterID = @CharacterID", key);
            return (gold, revision, string.Join(",", items.OrderBy(i => i)));
        }

        // The trade must reach the row lock before the claim commits, or the test proves nothing about the race.
        private async Task WaitUntilBlockedOnLock(Task trade)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            for (int attempt = 0; attempt < 200; attempt++)
            {
                Assert.False(trade.IsCompleted, "The trade finished while the claim still held the character row lock.");
                bool blocked = await connection.ExecuteScalarAsync<bool>(@"SELECT EXISTS (SELECT 1 FROM pg_stat_activity
                    WHERE datname = current_database() AND wait_event_type = 'Lock' AND query ILIKE '%FOR UPDATE%')");
                if (blocked)
                {
                    return;
                }
                await Task.Delay(50);
            }
            throw new TimeoutException("The trade never blocked on the character row lock.");
        }

        private async Task<(int First, int Second)> SeedTraders(Guid customerGUID)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            int classID = await connection.QuerySingleAsync<int>(
                @"INSERT INTO Class (CustomerGUID, ClassName, StartingMapName, X, Y, Z)
                  VALUES (@CustomerGUID, 'TestClass', 'TestMap', 0, 0, 0)
                  RETURNING ClassID",
                new { CustomerGUID = customerGUID });
            int first = await SeedCharacter(connection, customerGUID, classID, "TraderA", "Sword");
            int second = await SeedCharacter(connection, customerGUID, classID, "TraderB", "Bow");
            return (first, second);
        }

        private static async Task<int> SeedCharacter(NpgsqlConnection connection, Guid customerGUID, int classID,
            string charName, string item)
        {
            int characterID = await connection.QuerySingleAsync<int>(
                @"INSERT INTO Characters (CustomerGUID, CharName, X, Y, Z, ClassID, Gold)
                  VALUES (@CustomerGUID, @CharName, 0, 0, 0, @ClassID, @Gold)
                  RETURNING CharacterID",
                new { CustomerGUID = customerGUID, CharName = charName, ClassID = classID, Gold = StartingGold });
            int inventoryID = await connection.QuerySingleAsync<int>(
                @"INSERT INTO CharInventory (CustomerGUID, CharacterID, InventoryName, InventorySize)
                  VALUES (@CustomerGUID, @CharacterID, 'Bag', 16)
                  RETURNING CharInventoryID",
                new { CustomerGUID = customerGUID, CharacterID = characterID });
            await connection.ExecuteAsync(
                @"INSERT INTO CharInventoryItems (CustomerGUID, CharInventoryID, ItemIDTag, Quantity, InSlotNumber)
                  VALUES (@CustomerGUID, @CharInventoryID, @Item, 1, 0)",
                new { CustomerGUID = customerGUID, CharInventoryID = inventoryID, Item = item });
            return characterID;
        }
    }
}
