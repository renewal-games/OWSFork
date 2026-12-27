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
    // Issue #417: ResolveUndelivered put the refunded item back in the for-sale stock even when the shop was
    // closed or part-claimed. Claims only return QuantityPendingReturn, so the owner lost the item.
    public class PlayerShopRefundReturnTests : IClassFixture<PostgresTestDatabases>
    {
        private const int BuyerStartingGold = 100;
        private const int UnitPrice = 10;

        private readonly PostgresTestDatabases _databases;

        public PlayerShopRefundReturnTests(PostgresTestDatabases databases) => _databases = databases;

        [PostgresFact]
        public async Task RefundAfterClose_ReturnsTheItemsToTheOwner()
        {
            await using var conn = new NpgsqlConnection(_databases.ConnectionString(SchemaSource.Migrated));
            Scenario s = await OpenShop(conn, quantity: 5);
            Guid purchase = await Purchase(conn, s, 2);
            await Close(s);

            await Refund(conn, s, purchase);

            await AssertShop(conn, s, "closed", "pending", forSale: 0, pendingReturn: 5);
            ClaimEscrowResult claim = await ClaimEverythingListed(conn, s, expectedItems: 5);
            Assert.Equal("claimed", claim.SettlementStatus);
            Assert.Equal(0, claim.GoldClaimed);
            await AssertShop(conn, s, "closed", "claimed", forSale: 0, pendingReturn: 0, returned: 5);
        }

        [PostgresFact]
        public async Task RefundAfterCloseAndClaim_ReturnsTheItemsToTheOwner()
        {
            await using var conn = new NpgsqlConnection(_databases.ConnectionString(SchemaSource.Migrated));
            Scenario s = await OpenShop(conn, quantity: 5);
            Guid purchase = await Purchase(conn, s, 2);
            await Close(s);
            ClaimEscrowResult early = await ClaimEverythingListed(conn, s, expectedItems: 3);
            Assert.Equal("partially_claimed", early.SettlementStatus);

            await Refund(conn, s, purchase);

            await AssertShop(conn, s, "closed", "partially_claimed", forSale: 0, pendingReturn: 2, returned: 3);
            ClaimEscrowResult claim = await ClaimEverythingListed(conn, s, expectedItems: 2);
            Assert.Equal("claimed", claim.SettlementStatus);
            await AssertShop(conn, s, "closed", "claimed", forSale: 0, pendingReturn: 0, returned: 5);
        }

        [PostgresFact]
        public async Task RefundOfASoldOutShopTheOwnerAlreadyClaimed_ReturnsTheItemToTheOwner()
        {
            await using var conn = new NpgsqlConnection(_databases.ConnectionString(SchemaSource.Migrated));
            Scenario s = await OpenShop(conn, quantity: 1);
            Guid purchase = await Purchase(conn, s, 1);
            ClaimEscrowResult early = await ClaimEverythingListed(conn, s, expectedItems: 0);
            Assert.Equal("partially_claimed", early.SettlementStatus);

            await Refund(conn, s, purchase);

            await AssertShop(conn, s, "sold_out", "partially_claimed", forSale: 0, pendingReturn: 1);
            ClaimEscrowResult claim = await ClaimEverythingListed(conn, s, expectedItems: 1);
            Assert.Equal("claimed", claim.SettlementStatus);
            await AssertShop(conn, s, "sold_out", "claimed", forSale: 0, pendingReturn: 0, returned: 1);
        }

        [PostgresFact]
        public async Task RefundOfAClaimedShop_ListsTheShopForClaimingAgain()
        {
            // ClaimEscrow used to settle an open shop with nothing pending (issue #420); such rows can still exist.
            await using var conn = new NpgsqlConnection(_databases.ConnectionString(SchemaSource.Migrated));
            Scenario s = await OpenShop(conn, quantity: 1);
            await conn.ExecuteAsync("UPDATE PlayerShops SET SettlementStatus = 'claimed' WHERE PlayerShopID = @PlayerShopID",
                new { s.PlayerShopID });
            Guid purchase = await Purchase(conn, s, 1);
            Assert.Empty(await s.Shops.GetPendingClaims(s.CustomerGUID, s.OwnerID));

            await Refund(conn, s, purchase);

            await AssertShop(conn, s, "sold_out", "partially_claimed", forSale: 0, pendingReturn: 1);
            ClaimEscrowResult claim = await ClaimEverythingListed(conn, s, expectedItems: 1);
            Assert.Equal("claimed", claim.SettlementStatus);
        }

        [PostgresFact]
        public async Task RefundWhileTheShopCanStillSell_PutsTheItemsBackOnSale()
        {
            await using var conn = new NpgsqlConnection(_databases.ConnectionString(SchemaSource.Migrated));
            Scenario s = await OpenShop(conn, quantity: 3);
            Guid first = await Purchase(conn, s, 1);

            await Refund(conn, s, first);
            await AssertShop(conn, s, "open", "pending", forSale: 3, pendingReturn: 0);

            Guid all = await Purchase(conn, s, 3);
            await AssertShop(conn, s, "sold_out", "pending", forSale: 0, pendingReturn: 0);

            await Refund(conn, s, all);
            await AssertShop(conn, s, "open", "pending", forSale: 3, pendingReturn: 0);
        }

        // Issue #419: reopening the sold-out shop broke ux_playershops_open_per_account, and the whole refund rolled back.
        [PostgresFact]
        public async Task RefundOfASoldOutShop_WhenAnotherCharacterOnTheAccountOpenedAShop_ReturnsTheItemToTheOwner()
        {
            await using var conn = new NpgsqlConnection(_databases.ConnectionString(SchemaSource.Migrated));
            Scenario s = await OpenShop(conn, quantity: 1);
            Guid purchase = await Purchase(conn, s, 1);
            await AssertShop(conn, s, "sold_out", "pending", forSale: 0, pendingReturn: 0);
            int otherOwnerID = await SeedCharacter(conn, s.CustomerGUID, "RefundOther", 0, s.OwnerUserGUID);
            PlayerShopResult otherShop = await CreateShop(s.Shops, s.CustomerGUID, otherOwnerID, quantity: 1);
            Assert.True(otherShop.Success, otherShop.ReasonCode);

            await Refund(conn, s, purchase);

            await AssertRefundedToTheOwner(conn, s, purchase, otherShop.PlayerShopID);
        }

        // The other shop's insert commits while the refund is already reopening this one, after any check for it.
        [PostgresFact]
        public async Task RefundOfASoldOutShop_RacingAnotherShopOnTheAccount_ReturnsTheItemToTheOwner()
        {
            await using var conn = new NpgsqlConnection(_databases.ConnectionString(SchemaSource.Migrated));
            Scenario s = await OpenShop(conn, quantity: 1);
            Guid purchase = await Purchase(conn, s, 1);
            int otherOwnerID = await SeedCharacter(conn, s.CustomerGUID, "RefundOther", 0, s.OwnerUserGUID);

            await using var otherConn = new NpgsqlConnection(_databases.ConnectionString(SchemaSource.Migrated));
            await otherConn.OpenAsync();
            await using NpgsqlTransaction otherTx = await otherConn.BeginTransactionAsync();
            long otherShopID = await otherConn.ExecuteScalarAsync<long>(@"INSERT INTO PlayerShops
                (CustomerGUID, OwnerCharacterID, OwnerUserGUID, OwnerCharName, ShopName, ZoneName)
                VALUES (@CustomerGUID, @OtherOwnerID, @OwnerUserGUID, 'RefundOther', 'Other Shop', 'TestMap')
                RETURNING PlayerShopID",
                new { s.CustomerGUID, OtherOwnerID = otherOwnerID, s.OwnerUserGUID }, otherTx);

            Task refund = Refund(conn, s, purchase);
            await WaitUntilBlockedBy(otherConn.ProcessID, refund);
            await otherTx.CommitAsync();
            await refund;

            await AssertRefundedToTheOwner(conn, s, purchase, otherShopID);
        }

        private static async Task AssertRefundedToTheOwner(NpgsqlConnection conn, Scenario s, Guid purchase, long otherShopID)
        {
            Assert.Equal("restocked", await conn.ExecuteScalarAsync<string>(
                "SELECT State FROM PlayerShopPurchases WHERE OperationId = @purchase", new { purchase }));
            Assert.Equal("open", await conn.ExecuteScalarAsync<string>(
                "SELECT SaleStatus FROM PlayerShops WHERE PlayerShopID = @otherShopID", new { otherShopID }));
            await AssertShop(conn, s, "sold_out", "pending", forSale: 0, pendingReturn: 1);

            ClaimEscrowResult claim = await ClaimEverythingListed(conn, s, expectedItems: 1);
            Assert.Equal("claimed", claim.SettlementStatus);
            Assert.Equal(0, claim.GoldClaimed);
            await AssertShop(conn, s, "sold_out", "claimed", forSale: 0, pendingReturn: 0, returned: 1);
        }

        private async Task WaitUntilBlockedBy(int processID, Task blocked)
        {
            await using var monitor = new NpgsqlConnection(_databases.ConnectionString(SchemaSource.Migrated));
            for (int attempt = 0; attempt < 200; attempt++)
            {
                if (await monitor.ExecuteScalarAsync<bool>(
                    "SELECT EXISTS (SELECT 1 FROM pg_stat_activity WHERE @processID = ANY(pg_blocking_pids(pid)))", new { processID }))
                {
                    return;
                }
                Assert.False(blocked.IsCompleted, "The refund finished without waiting for the other shop's insert.");
                await Task.Delay(50);
            }
            Assert.Fail("The refund never waited for the other shop's insert.");
        }

        private sealed class Scenario
        {
            public Guid OwnerUserGUID;
            public PlayerShopsRepository Shops;
            public Guid CustomerGUID;
            public int OwnerID;
            public int BuyerID;
            public long PlayerShopID;
            public long PlayerShopItemID;
        }

        private async Task<Scenario> OpenShop(NpgsqlConnection conn, int quantity)
        {
            var shops = new PlayerShopsRepository(Microsoft.Extensions.Options.Options.Create(new StorageOptions
            {
                OWSDBBackend = "postgres", OWSDBConnectionString = _databases.ConnectionString(SchemaSource.Migrated)
            }));
            Guid customerGUID = Guid.NewGuid();
            Guid ownerUserGUID = await SeedUser(conn, customerGUID);
            int ownerID = await SeedCharacter(conn, customerGUID, "RefundOwner", 0, ownerUserGUID);
            int buyerID = await SeedCharacter(conn, customerGUID, "RefundBuyer", BuyerStartingGold, await SeedUser(conn, customerGUID));

            PlayerShopResult created = await CreateShop(shops, customerGUID, ownerID, quantity);
            Assert.True(created.Success, created.ReasonCode);

            return new Scenario
            {
                Shops = shops, CustomerGUID = customerGUID, OwnerUserGUID = ownerUserGUID, OwnerID = ownerID, BuyerID = buyerID,
                PlayerShopID = created.PlayerShopID,
                PlayerShopItemID = await conn.ExecuteScalarAsync<long>(
                    "SELECT PlayerShopItemID FROM PlayerShopItems WHERE PlayerShopID = @PlayerShopID",
                    new { created.PlayerShopID })
            };
        }

        private static Task<PlayerShopResult> CreateShop(PlayerShopsRepository shops, Guid customerGUID, int ownerID, int quantity) =>
            shops.CreateShop(customerGUID, new CreateShopInput
            {
                OperationId = Guid.NewGuid(), OwnerCharacterID = ownerID, ShopName = "Refund Shop",
                ZoneName = "TestMap", ExpectedRevision = 0, OpeningFeeGold = 0,
                Listings = new List<PlayerShopListingInput>
                {
                    new() { ListingIndex = 0, ItemIDTag = "Potion", Quantity = quantity, UnitPriceGold = UnitPrice, TaxRateBps = 500 }
                },
                PostEscrowInventory = new List<UpdateCharacterInventory>()
            });

        private static async Task<Guid> Purchase(NpgsqlConnection conn, Scenario s, int quantity)
        {
            Guid operationId = Guid.NewGuid();
            PurchaseResult purchase = await s.Shops.Purchase(s.CustomerGUID, new PurchaseInput
            {
                OperationId = operationId, PlayerShopID = s.PlayerShopID, PlayerShopItemID = s.PlayerShopItemID,
                Quantity = quantity, BuyerCharacterID = s.BuyerID, ExpectedUnitPrice = UnitPrice,
                BuyerExpectedRevision = await Revision(conn, s.CustomerGUID, s.BuyerID)
            });
            Assert.True(purchase.Success, purchase.ReasonCode);
            return operationId;
        }

        private static async Task Close(Scenario s)
        {
            PlayerShopResult closed = await s.Shops.CloseShop(s.CustomerGUID, Guid.NewGuid(), s.PlayerShopID, s.OwnerID);
            Assert.True(closed.Success, closed.ReasonCode);
        }

        private static async Task Refund(NpgsqlConnection conn, Scenario s, Guid purchaseOperationId)
        {
            ResolveUndeliveredResult resolve = await s.Shops.ResolveUndelivered(s.CustomerGUID, purchaseOperationId);
            Assert.True(resolve.Success, resolve.ReasonCode);
            Assert.Equal(BuyerStartingGold, await conn.ExecuteScalarAsync<int>(
                "SELECT Gold FROM Characters WHERE CustomerGUID = @CustomerGUID AND CharacterID = @BuyerID",
                new { s.CustomerGUID, s.BuyerID }));
        }

        // Claims what GetPendingClaims lists, as the zone does.
        private static async Task<ClaimEscrowResult> ClaimEverythingListed(NpgsqlConnection conn, Scenario s, int expectedItems)
        {
            PendingClaimView listed = Assert.Single(await s.Shops.GetPendingClaims(s.CustomerGUID, s.OwnerID));
            Assert.Equal(s.PlayerShopID, listed.PlayerShopID);
            Assert.Equal(expectedItems, listed.Items.Sum(i => i.QuantityPendingReturn));
            return await Claim(conn, s, listed.Items
                .Select(i => new ClaimItemInput { PlayerShopItemID = i.PlayerShopItemID, QuantityToReturn = i.QuantityPendingReturn })
                .ToList());
        }

        private static async Task<ClaimEscrowResult> Claim(NpgsqlConnection conn, Scenario s, List<ClaimItemInput> items)
        {
            ClaimEscrowResult claim = await s.Shops.ClaimEscrow(s.CustomerGUID, new ClaimEscrowInput
            {
                OperationId = Guid.NewGuid(), PlayerShopID = s.PlayerShopID, OwnerCharacterID = s.OwnerID,
                ClaimGold = true, ClaimXp = true, ExpectedRevision = await Revision(conn, s.CustomerGUID, s.OwnerID),
                ClaimedItems = items, PostClaimInventory = new List<UpdateCharacterInventory>()
            });
            Assert.True(claim.Success, claim.ReasonCode);
            return claim;
        }

        private static async Task AssertShop(NpgsqlConnection conn, Scenario s, string saleStatus, string settlementStatus,
            int forSale, int pendingReturn, int returned = 0)
        {
            var row = await conn.QuerySingleAsync<(string, string, int, int, int)>(@"SELECT S.SaleStatus, S.SettlementStatus,
                    I.QuantityRemainingForSale, I.QuantityPendingReturn, I.QuantityReturned
                FROM PlayerShops S JOIN PlayerShopItems I ON I.PlayerShopID = S.PlayerShopID
                WHERE S.PlayerShopID = @PlayerShopID", new { s.PlayerShopID });
            Assert.Equal((saleStatus, settlementStatus, forSale, pendingReturn, returned), row);
        }

        private static async Task<Guid> SeedUser(NpgsqlConnection conn, Guid customerGUID)
        {
            Guid userGUID = Guid.NewGuid();
            await conn.ExecuteAsync(@"INSERT INTO Users
                (UserGUID, CustomerGUID, FirstName, LastName, Email, PasswordHash, Role)
                VALUES (@UserGUID, @CustomerGUID, 'Test', 'User', @Email, 'x', 'Player')",
                new { UserGUID = userGUID, CustomerGUID = customerGUID, Email = $"{userGUID:N}@example.com" });
            return userGUID;
        }

        private static async Task<int> SeedCharacter(NpgsqlConnection conn, Guid customerGUID, string name, int gold, Guid userGUID)
        {
            int classID = await conn.ExecuteScalarAsync<int>(@"INSERT INTO Class (CustomerGUID, ClassName, StartingMapName, X, Y, Z)
                VALUES (@CustomerGUID, @ClassName, 'TestMap', 0, 0, 0) RETURNING ClassID",
                new { CustomerGUID = customerGUID, ClassName = "Class" + name });
            int id = await conn.ExecuteScalarAsync<int>(@"INSERT INTO Characters
                (CustomerGUID, UserGUID, CharName, X, Y, Z, ClassID, Gold)
                VALUES (@CustomerGUID, @UserGUID, @Name, 0, 0, 0, @ClassID, @Gold)
                RETURNING CharacterID",
                new { CustomerGUID = customerGUID, UserGUID = userGUID, Name = name + customerGUID.ToString("N").Substring(0, 8), ClassID = classID, Gold = gold });
            await conn.ExecuteAsync(@"INSERT INTO CharInventory
                (CustomerGUID, CharacterID, InventoryName, InventorySize) VALUES (@CustomerGUID, @CharacterID, 'Bag', 16)",
                new { CustomerGUID = customerGUID, CharacterID = id });
            return id;
        }

        private static Task<long> Revision(NpgsqlConnection conn, Guid customerGUID, int characterID) =>
            conn.ExecuteScalarAsync<long>("SELECT EconomyRevision FROM Characters WHERE CustomerGUID = @CustomerGUID AND CharacterID = @CharacterID",
                new { CustomerGUID = customerGUID, CharacterID = characterID });
    }
}
