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
    // Issue #420: ClaimEscrow settled an open shop as 'claimed'. The stock that CloseShop later moved to pending
    // return was then hidden from the owner, because GetPendingClaims skips claimed shops.
    public class PlayerShopOpenShopClaimTests : IClassFixture<PostgresTestDatabases>
    {
        private const int OwnerStartingGold = 50;
        private const int BuyerStartingGold = 100;
        private const int UnitPrice = 10;

        private readonly PostgresTestDatabases _databases;

        public PlayerShopOpenShopClaimTests(PostgresTestDatabases databases) => _databases = databases;

        [PostgresFact]
        public async Task StaleClaimAfterARefundReopenedTheShop_IsRefusedAndTheItemStaysClaimable()
        {
            await using var conn = new NpgsqlConnection(_databases.ConnectionString(SchemaSource.Migrated));
            Scenario s = await OpenShop(conn, quantity: 1);
            Guid purchase = await Purchase(conn, s, 1);
            // The owner's zone lists the claims now, while the shop is sold out with nothing to return.
            PendingClaimView cached = Assert.Single(await s.Shops.GetPendingClaims(s.CustomerGUID, s.OwnerID));
            Assert.Equal("sold_out", cached.SaleStatus);
            Assert.Empty(cached.Items);

            ResolveUndeliveredResult refund = await s.Shops.ResolveUndelivered(s.CustomerGUID, purchase);
            Assert.True(refund.Success, refund.ReasonCode);
            await AssertShop(conn, s, "open", "pending", forSale: 1, pendingReturn: 0);

            long revision = await Revision(conn, s.CustomerGUID, s.OwnerID);
            ClaimEscrowInput stale = await ClaimInput(conn, s, new List<ClaimItemInput>());
            ClaimEscrowResult refused = await s.Shops.ClaimEscrow(s.CustomerGUID, stale);

            Assert.False(refused.Success);
            Assert.Equal("stale", refused.ReasonCode);
            await AssertShop(conn, s, "open", "pending", forSale: 1, pendingReturn: 0);
            Assert.Equal(revision, await Revision(conn, s.CustomerGUID, s.OwnerID));
            Assert.Equal(OwnerStartingGold, await Gold(conn, s));
            Assert.Equal(new[] { "Keepsake" }, await Bag(conn, s)); // the claim carried an empty bag

            await Close(s);

            await AssertShop(conn, s, "closed", "pending", forSale: 0, pendingReturn: 1);
            ClaimEscrowResult claim = await ClaimEverythingListed(conn, s, expectedItems: 1);
            Assert.Equal("claimed", claim.SettlementStatus);
            await AssertShop(conn, s, "closed", "claimed", forSale: 0, pendingReturn: 0, returned: 1);
        }

        [PostgresFact]
        public async Task ClosingAnOpenShopAlreadyMarkedClaimed_ListsItsStock()
        {
            await using var conn = new NpgsqlConnection(_databases.ConnectionString(SchemaSource.Migrated));
            Scenario s = await OpenShop(conn, quantity: 3);
            await MarkClaimed(conn, s);

            await Close(s);

            await AssertShop(conn, s, "closed", "pending", forSale: 0, pendingReturn: 3);
            ClaimEscrowResult claim = await ClaimEverythingListed(conn, s, expectedItems: 3);
            Assert.Equal("claimed", claim.SettlementStatus);
        }

        [PostgresFact]
        public async Task ClosingASoldOutShopMarkedClaimedWithUnclaimedProceeds_ListsTheProceeds()
        {
            // Marked while open, then sold out: no item is owed, only the gold of the delivered sale.
            await using var conn = new NpgsqlConnection(_databases.ConnectionString(SchemaSource.Migrated));
            Scenario s = await OpenShop(conn, quantity: 1);
            await MarkClaimed(conn, s);
            await Deliver(conn, s, await Purchase(conn, s, 1));

            await Close(s);

            await AssertShop(conn, s, "closed", "pending", forSale: 0, pendingReturn: 0);
            ClaimEscrowResult claim = await ClaimEverythingListed(conn, s, expectedItems: 0);
            Assert.Equal("claimed", claim.SettlementStatus);
            Assert.Equal(UnitPrice, claim.GoldClaimed);
            Assert.Equal(OwnerStartingGold + UnitPrice, await Gold(conn, s));
        }

        [PostgresFact]
        public async Task ClosingASettledSoldOutShop_StaysClaimed()
        {
            await using var conn = new NpgsqlConnection(_databases.ConnectionString(SchemaSource.Migrated));
            Scenario s = await OpenShop(conn, quantity: 1);
            await Deliver(conn, s, await Purchase(conn, s, 1));
            // A sold-out shop is claimable without closing it first.
            ClaimEscrowResult claim = await ClaimEverythingListed(conn, s, expectedItems: 0);
            Assert.Equal("claimed", claim.SettlementStatus);
            Assert.Equal(UnitPrice, claim.GoldClaimed);

            await Close(s);

            await AssertShop(conn, s, "closed", "claimed", forSale: 0, pendingReturn: 0);
            Assert.Empty(await s.Shops.GetPendingClaims(s.CustomerGUID, s.OwnerID));
        }

        [PostgresFact]
        public async Task RetryOfACommittedClaim_IsReplayedEvenIfTheShopIsOpen()
        {
            // The replay check runs before the open-shop check, so a lost reply is still answered.
            await using var conn = new NpgsqlConnection(_databases.ConnectionString(SchemaSource.Migrated));
            Scenario s = await OpenShop(conn, quantity: 1);
            await Close(s);
            ClaimEscrowInput input = await ClaimInput(conn, s, new List<ClaimItemInput>
            {
                new() { PlayerShopItemID = s.PlayerShopItemID, QuantityToReturn = 1 }
            });
            ClaimEscrowResult first = await s.Shops.ClaimEscrow(s.CustomerGUID, input);
            Assert.True(first.Success, first.ReasonCode);
            await conn.ExecuteAsync("UPDATE PlayerShops SET SaleStatus = 'open' WHERE PlayerShopID = @PlayerShopID", new { s.PlayerShopID });

            ClaimEscrowResult retried = await s.Shops.ClaimEscrow(s.CustomerGUID, input);

            Assert.True(retried.Success, retried.ReasonCode);
            Assert.Equal(first.NewRevision, retried.NewRevision);
            Assert.Equal("claimed", retried.SettlementStatus);
        }

        private sealed class Scenario
        {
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
            int ownerID = await SeedCharacter(conn, customerGUID, "ClaimOwner", OwnerStartingGold);
            int buyerID = await SeedCharacter(conn, customerGUID, "ClaimBuyer", BuyerStartingGold);

            PlayerShopResult created = await shops.CreateShop(customerGUID, new CreateShopInput
            {
                OperationId = Guid.NewGuid(), OwnerCharacterID = ownerID, ShopName = "Claim Shop",
                ZoneName = "TestMap", ExpectedRevision = 0, OpeningFeeGold = 0,
                Listings = new List<PlayerShopListingInput>
                {
                    new() { ListingIndex = 0, ItemIDTag = "Potion", Quantity = quantity, UnitPriceGold = UnitPrice, TaxRateBps = 500 }
                },
                PostEscrowInventory = new List<UpdateCharacterInventory>
                {
                    new() { ItemIDTag = "Keepsake", Quantity = 1, InSlotNumber = 0, CustomData = "" }
                }
            });
            Assert.True(created.Success, created.ReasonCode);

            return new Scenario
            {
                Shops = shops, CustomerGUID = customerGUID, OwnerID = ownerID, BuyerID = buyerID,
                PlayerShopID = created.PlayerShopID,
                PlayerShopItemID = await conn.ExecuteScalarAsync<long>(
                    "SELECT PlayerShopItemID FROM PlayerShopItems WHERE PlayerShopID = @PlayerShopID",
                    new { created.PlayerShopID })
            };
        }

        // The state a claim on an open shop left behind before the fix.
        private static Task MarkClaimed(NpgsqlConnection conn, Scenario s) =>
            conn.ExecuteAsync("UPDATE PlayerShops SET SettlementStatus = 'claimed', SettledAt = now() WHERE PlayerShopID = @PlayerShopID",
                new { s.PlayerShopID });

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

        private static async Task Deliver(NpgsqlConnection conn, Scenario s, Guid purchaseOperationId)
        {
            SuccessAndErrorMessage delivered = await s.Shops.ConfirmDelivery(s.CustomerGUID, new ConfirmDeliveryInput
            {
                OperationId = purchaseOperationId, BuyerCharacterID = s.BuyerID,
                ExpectedRevision = await Revision(conn, s.CustomerGUID, s.BuyerID),
                PostDeliveryInventory = new List<UpdateCharacterInventory>()
            });
            Assert.True(delivered.Success, delivered.ErrorMessage);
        }

        private static async Task Close(Scenario s)
        {
            PlayerShopResult closed = await s.Shops.CloseShop(s.CustomerGUID, Guid.NewGuid(), s.PlayerShopID, s.OwnerID);
            Assert.True(closed.Success, closed.ReasonCode);
        }

        // Claims what GetPendingClaims lists, as the zone does.
        private static async Task<ClaimEscrowResult> ClaimEverythingListed(NpgsqlConnection conn, Scenario s, int expectedItems)
        {
            PendingClaimView listed = Assert.Single(await s.Shops.GetPendingClaims(s.CustomerGUID, s.OwnerID));
            Assert.Equal(s.PlayerShopID, listed.PlayerShopID);
            Assert.Equal(expectedItems, listed.Items.Sum(i => i.QuantityPendingReturn));
            ClaimEscrowResult claim = await s.Shops.ClaimEscrow(s.CustomerGUID, await ClaimInput(conn, s, listed.Items
                .Select(i => new ClaimItemInput { PlayerShopItemID = i.PlayerShopItemID, QuantityToReturn = i.QuantityPendingReturn })
                .ToList()));
            Assert.True(claim.Success, claim.ReasonCode);
            return claim;
        }

        private static async Task<ClaimEscrowInput> ClaimInput(NpgsqlConnection conn, Scenario s, List<ClaimItemInput> items) =>
            new()
            {
                OperationId = Guid.NewGuid(), PlayerShopID = s.PlayerShopID, OwnerCharacterID = s.OwnerID,
                ClaimGold = true, ClaimXp = true, ExpectedRevision = await Revision(conn, s.CustomerGUID, s.OwnerID),
                ClaimedItems = items, PostClaimInventory = new List<UpdateCharacterInventory>()
            };

        private static async Task AssertShop(NpgsqlConnection conn, Scenario s, string saleStatus, string settlementStatus,
            int forSale, int pendingReturn, int returned = 0)
        {
            var row = await conn.QuerySingleAsync<(string, string, int, int, int)>(@"SELECT S.SaleStatus, S.SettlementStatus,
                    I.QuantityRemainingForSale, I.QuantityPendingReturn, I.QuantityReturned
                FROM PlayerShops S JOIN PlayerShopItems I ON I.PlayerShopID = S.PlayerShopID
                WHERE S.PlayerShopID = @PlayerShopID", new { s.PlayerShopID });
            Assert.Equal((saleStatus, settlementStatus, forSale, pendingReturn, returned), row);
        }

        private static async Task<int> SeedCharacter(NpgsqlConnection conn, Guid customerGUID, string name, int gold)
        {
            Guid userGUID = Guid.NewGuid();
            await conn.ExecuteAsync(@"INSERT INTO Users
                (UserGUID, CustomerGUID, FirstName, LastName, Email, PasswordHash, Role)
                VALUES (@UserGUID, @CustomerGUID, 'Test', 'User', @Email, 'x', 'Player')",
                new { UserGUID = userGUID, CustomerGUID = customerGUID, Email = $"{userGUID:N}@example.com" });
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

        private static Task<int> Gold(NpgsqlConnection conn, Scenario s) =>
            conn.ExecuteScalarAsync<int>("SELECT Gold FROM Characters WHERE CustomerGUID = @CustomerGUID AND CharacterID = @OwnerID",
                new { s.CustomerGUID, s.OwnerID });

        private static async Task<string[]> Bag(NpgsqlConnection conn, Scenario s) =>
            (await conn.QueryAsync<string>(@"SELECT CII.ItemIDTag FROM CharInventoryItems CII
                JOIN CharInventory CI ON CI.CharInventoryID = CII.CharInventoryID AND CI.CustomerGUID = CII.CustomerGUID
                WHERE CI.CustomerGUID = @CustomerGUID AND CI.CharacterID = @OwnerID",
                new { s.CustomerGUID, s.OwnerID })).ToArray();

        private static Task<long> Revision(NpgsqlConnection conn, Guid customerGUID, int characterID) =>
            conn.ExecuteScalarAsync<long>("SELECT EconomyRevision FROM Characters WHERE CustomerGUID = @CustomerGUID AND CharacterID = @CharacterID",
                new { CustomerGUID = customerGUID, CharacterID = characterID });
    }
}
