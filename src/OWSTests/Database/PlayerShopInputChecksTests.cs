using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Dapper;
using Npgsql;
using OWSData.Models.Composites;
using OWSData.Models.StoredProcs;
using OWSData.Repositories.Implementations.Postgres;
using OWSShared.Options;
using OWSTests.CharacterPersistence;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Xunit;

namespace OWSTests.Database
{
    // Issue #418: the player shop writes refuse a quantity, a buyer or an OperationId that cannot be right, and an
    // OperationId replays only the kind of operation that recorded it.
    [Collection(ServiceHostEnvironmentCollection.Name)]
    public class PlayerShopInputChecksTests : IClassFixture<CharacterPersistenceHost>
    {
        private const int StartingGold = 100;
        private const int UnitPrice = 10;
        private const int Tax = 1; // ceil(10 * 5%)
        private const int Listed = 3;

        private readonly CharacterPersistenceHost _host;

        public PlayerShopInputChecksTests(CharacterPersistenceHost host) => _host = host;

        private string ConnectionString => _host.ConnectionString;

        private sealed record WriteResult(bool Success, string ReasonCode, string ErrorMessage);

        [PostgresTheory]
        [InlineData("CreateShop", "Listings")]
        [InlineData("CreateShop", "PostEscrowInventory")]
        [InlineData("ConfirmDelivery", "PostDeliveryInventory")]
        [InlineData("ClaimEscrow", "PostClaimInventory")]
        [InlineData("VendorTrade", "PostTradeInventory")]
        [InlineData("PlayerTrade", "PostTradeInventory", "First")]
        [InlineData("PlayerTrade", "PostTradeInventory", "Second")]
        public async Task RequiredList_AbsentOrNull_LeavesStateIntact_EmptyArrayCommits(
            string action, string field, string side = null)
        {
            await using var conn = new NpgsqlConnection(ConnectionString);
            Scenario s = await OpenShop(conn);
            using HttpClient client = _host.CreateClient(true, s.CustomerGUID, TestServiceKey.Key);

            // Use the character holding the bow as the buyer so a lost bag is observable.
            PurchaseInput purchase = await PurchaseOf(conn, s, 1);
            purchase.BuyerCharacterID = s.OtherID;
            if (action is "ConfirmDelivery" or "ClaimEscrow")
                Assert.True((await s.Shops.Purchase(s.CustomerGUID, purchase)).Success);
            if (action == "ClaimEscrow")
            {
                Assert.True((await Confirm(conn, s, purchase.OperationId, s.OtherID)).Success);
                Assert.True((await s.Shops.CloseShop(s.CustomerGUID, Guid.NewGuid(), s.PlayerShopID, s.OwnerID)).Success);
            }

            CharacterState owner = await Character(conn, s, s.OwnerID);
            CharacterState buyer = await Character(conn, s, s.BuyerID);
            CharacterState other = await Character(conn, s, s.OtherID);
            ShopState shop = await Shop(conn, s);
            object input = action switch
            {
                "CreateShop" => ShopOf(s.OtherID, Guid.NewGuid()),
                "ConfirmDelivery" => new ConfirmDeliveryInput
                {
                    OperationId = purchase.OperationId, BuyerCharacterID = s.OtherID, ExpectedRevision = other.Revision
                },
                "ClaimEscrow" => new ClaimEscrowInput
                {
                    OperationId = Guid.NewGuid(), PlayerShopID = s.PlayerShopID, OwnerCharacterID = s.OwnerID,
                    ClaimGold = true, ExpectedRevision = owner.Revision
                },
                "VendorTrade" => await SellFor(conn, s, s.OtherID, 5),
                "PlayerTrade" => TradeOf(Guid.NewGuid(), s, buyer, other),
                _ => throw new ArgumentOutOfRangeException(nameof(action))
            };

            JsonObject body = JsonSerializer.SerializeToNode(input).AsObject();
            JsonObject target = side == null ? body : body[side].AsObject();
            Assert.True(target.Remove(field));
            await AssertRejected();
            target[field] = null;
            await AssertRejected();

            // A corrected request with the same operation ID can still commit, even with an empty list.
            target[field] = new JsonArray();
            WriteResult result = await Send();
            Assert.True(result.Success, result.ReasonCode ?? result.ErrorMessage);
            if (action == "ConfirmDelivery")
            {
                Assert.Equal("delivered", await PurchaseState(conn, purchase.OperationId));
                Assert.Empty((await Character(conn, s, s.OtherID)).Items);
            }

            async Task<WriteResult> Send()
            {
                using HttpResponseMessage response = await client.PostAsJsonAsync($"api/PlayerShops/{action}", new { Input = body });
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadFromJsonAsync<WriteResult>();
            }

            async Task AssertRejected()
            {
                WriteResult rejected = await Send();
                Assert.False(rejected.Success);
                Assert.Equal("bad_request", rejected.ReasonCode ?? rejected.ErrorMessage);
                Assert.Equal(owner, await Character(conn, s, s.OwnerID));
                Assert.Equal(buyer, await Character(conn, s, s.BuyerID));
                Assert.Equal(other, await Character(conn, s, s.OtherID));
                Assert.Equal(shop, await Shop(conn, s));
                Assert.Equal(0, await ShopCount(conn, s, s.OtherID));
                if (action == "ConfirmDelivery")
                    Assert.Equal("paid", await PurchaseState(conn, purchase.OperationId));
            }
        }

        [PostgresTheory]
        [InlineData(0)]
        [InlineData(-1)]
        public async Task Purchase_WithoutAPositiveQuantity_IsRefusedAndNothingMoves(int quantity)
        {
            await using var conn = new NpgsqlConnection(ConnectionString);
            Scenario s = await OpenShop(conn);
            // Pending proceeds are what a negative purchase would pay the buyer from.
            Assert.True((await s.Shops.Purchase(s.CustomerGUID, await PurchaseOf(conn, s, 1))).Success);
            ShopState shopBefore = await Shop(conn, s);
            CharacterState buyerBefore = await Character(conn, s, s.BuyerID);
            Assert.Equal(new ShopState("open", Listed - 1, UnitPrice), shopBefore);
            Assert.Equal(StartingGold - UnitPrice - Tax, buyerBefore.Gold);

            PurchaseInput input = await PurchaseOf(conn, s, quantity);
            PurchaseResult result = await s.Shops.Purchase(s.CustomerGUID, input);

            Assert.False(result.Success);
            Assert.Equal("bad_request", result.ReasonCode);
            Assert.Equal(shopBefore, await Shop(conn, s));
            Assert.Equal(buyerBefore, await Character(conn, s, s.BuyerID));
            Assert.Null(await PurchaseState(conn, input.OperationId));
        }

        [PostgresFact]
        public async Task ConfirmDelivery_ForAnotherCharacter_IsRefusedAndThePurchaseStaysPaid()
        {
            await using var conn = new NpgsqlConnection(ConnectionString);
            Scenario s = await OpenShop(conn);
            PurchaseInput purchase = await PurchaseOf(conn, s, 1);
            Assert.True((await s.Shops.Purchase(s.CustomerGUID, purchase)).Success);
            CharacterState otherBefore = await Character(conn, s, s.OtherID);
            CharacterState buyerBefore = await Character(conn, s, s.BuyerID);
            Assert.Equal("Bow", otherBefore.Items);

            SuccessAndErrorMessage refused = await Confirm(conn, s, purchase.OperationId, s.OtherID);

            Assert.False(refused.Success);
            Assert.Equal("bad_request", refused.ErrorMessage);
            Assert.Equal(otherBefore, await Character(conn, s, s.OtherID));
            Assert.Equal(buyerBefore, await Character(conn, s, s.BuyerID));
            Assert.Equal("paid", await PurchaseState(conn, purchase.OperationId));

            // The buyer can still take the delivery, and a retry of it is still answered with success.
            SuccessAndErrorMessage delivered = await Confirm(conn, s, purchase.OperationId, s.BuyerID);
            Assert.True(delivered.Success, delivered.ErrorMessage);
            Assert.Equal("delivered", await PurchaseState(conn, purchase.OperationId));
            CharacterState buyerDelivered = await Character(conn, s, s.BuyerID);
            Assert.Equal("Sword", buyerDelivered.Items);
            Assert.True((await Confirm(conn, s, purchase.OperationId, s.BuyerID)).Success);
            Assert.Equal(buyerDelivered, await Character(conn, s, s.BuyerID));
        }

        [PostgresFact]
        public async Task Purchase_WithAnEmptyOperationId_IsRefused()
        {
            await using var conn = new NpgsqlConnection(ConnectionString);
            Scenario s = await OpenShop(conn);
            ShopState shopBefore = await Shop(conn, s);
            CharacterState buyerBefore = await Character(conn, s, s.BuyerID);
            PurchaseInput input = await PurchaseOf(conn, s, 1);
            input.OperationId = Guid.Empty;

            PurchaseResult result = await s.Shops.Purchase(s.CustomerGUID, input);

            Assert.False(result.Success);
            Assert.Equal("bad_request", result.ReasonCode);
            Assert.Equal(shopBefore, await Shop(conn, s));
            Assert.Equal(buyerBefore, await Character(conn, s, s.BuyerID));
        }

        [PostgresFact]
        public async Task CreateShop_WithAnEmptyOperationId_IsRefused()
        {
            await using var conn = new NpgsqlConnection(ConnectionString);
            Scenario s = await OpenShop(conn);
            CharacterState otherBefore = await Character(conn, s, s.OtherID);

            PlayerShopResult result = await s.Shops.CreateShop(s.CustomerGUID, ShopOf(s.OtherID, Guid.Empty));

            Assert.False(result.Success);
            Assert.Equal("bad_request", result.ReasonCode);
            Assert.Equal(otherBefore, await Character(conn, s, s.OtherID));
            Assert.Equal(0, await ShopCount(conn, s, s.OtherID));
        }

        // Issue #529: only the one-open-shop index means account_cap. Other duplicates are a bad request, and the log
        // names the constraint.
        [PostgresTheory]
        [InlineData("ListingIndex", "ux_playershopitems_shop_slot")]
        [InlineData("InSlotNumber", "pk_charinventoryitems")]
        public async Task CreateShop_WithADuplicateSlot_IsABadRequestAndNothingMoves(string duplicated, string constraint)
        {
            await using var conn = new NpgsqlConnection(ConnectionString);
            Scenario s = await OpenShop(conn);
            CharacterState otherBefore = await Character(conn, s, s.OtherID);
            CreateShopInput input = ShopOf(s.OtherID, Guid.NewGuid());
            if (duplicated == "ListingIndex")
                input.Listings.AddRange(ShopOf(s.OtherID, Guid.NewGuid()).Listings);
            else
                input.PostEscrowInventory = Bag("Bow").Concat(Bag("Sword")).ToList();

            PlayerShopResult result;
            LogEvent[] logged;
            using (var log = new CapturedLog())
            {
                result = await s.Shops.CreateShop(s.CustomerGUID, input);
                logged = log.Events();
            }

            Assert.False(result.Success);
            Assert.Equal("bad_request", result.ReasonCode);
            Assert.Equal(otherBefore, await Character(conn, s, s.OtherID));
            Assert.Equal(0, await ShopCount(conn, s, s.OtherID));
            LogEvent warning = Assert.Single(logged, e => e.MessageTemplate.Text.StartsWith("create_shop_duplicate "));
            Assert.Equal(constraint, Assert.IsType<ScalarValue>(warning.Properties["Constraint"]).Value);
        }

        [PostgresFact]
        public async Task CreateShop_RacingAnotherOpenOnTheAccount_IsAnsweredAccountCap()
        {
            await using var conn = new NpgsqlConnection(ConnectionString);
            Scenario s = await OpenShop(conn);
            CharacterState otherBefore = await Character(conn, s, s.OtherID);

            // The account's other shop is inserted but not committed: CreateShop's own count cannot see it, so the
            // index has to refuse the second one.
            await using var rival = new NpgsqlConnection(ConnectionString);
            await rival.OpenAsync();
            await using NpgsqlTransaction rivalTx = await rival.BeginTransactionAsync();
            await rival.ExecuteAsync(@"INSERT INTO PlayerShops
                (CustomerGUID, OwnerCharacterID, OwnerUserGUID, OwnerCharName, ShopName, ZoneName)
                SELECT CustomerGUID, @BuyerID, UserGUID, 'Rival', 'Rival Shop', 'OtherMap' FROM Characters
                WHERE CustomerGUID = @CustomerGUID AND CharacterID = @OtherID",
                new { s.CustomerGUID, s.BuyerID, s.OtherID }, rivalTx);
            Task<PlayerShopResult> create = s.Shops.CreateShop(s.CustomerGUID, ShopOf(s.OtherID, Guid.NewGuid()));
            await WaitUntilBlockedBy(conn, rival.ProcessID, create);
            await rivalTx.CommitAsync();

            PlayerShopResult result = await create;
            Assert.False(result.Success);
            Assert.Equal("account_cap", result.ReasonCode);
            Assert.Equal(otherBefore, await Character(conn, s, s.OtherID));
            Assert.Equal(0, await ShopCount(conn, s, s.OtherID));
        }

        [PostgresFact]
        public async Task CloseShop_WithAnEmptyOperationId_IsRefused()
        {
            await using var conn = new NpgsqlConnection(ConnectionString);
            Scenario s = await OpenShop(conn);
            ShopState shopBefore = await Shop(conn, s);

            PlayerShopResult result = await s.Shops.CloseShop(s.CustomerGUID, Guid.Empty, s.PlayerShopID, s.OwnerID);

            Assert.False(result.Success);
            Assert.Equal("bad_request", result.ReasonCode);
            Assert.Equal(shopBefore, await Shop(conn, s));
        }

        [PostgresFact]
        public async Task ClaimEscrow_WithAnEmptyOperationId_IsRefused()
        {
            await using var conn = new NpgsqlConnection(ConnectionString);
            Scenario s = await OpenShop(conn);
            PurchaseInput purchase = await PurchaseOf(conn, s, 1);
            Assert.True((await s.Shops.Purchase(s.CustomerGUID, purchase)).Success);
            Assert.True((await Confirm(conn, s, purchase.OperationId, s.BuyerID)).Success);
            ShopState shopBefore = await Shop(conn, s);
            CharacterState ownerBefore = await Character(conn, s, s.OwnerID);
            Assert.Equal(UnitPrice, shopBefore.ProceedsPending);

            ClaimEscrowResult result = await s.Shops.ClaimEscrow(s.CustomerGUID, new ClaimEscrowInput
            {
                OperationId = Guid.Empty, PlayerShopID = s.PlayerShopID, OwnerCharacterID = s.OwnerID,
                ClaimGold = true, ClaimXp = true, ExpectedRevision = ownerBefore.Revision, PostClaimInventory = new()
            });

            Assert.False(result.Success);
            Assert.Equal("bad_request", result.ReasonCode);
            Assert.Equal(shopBefore, await Shop(conn, s));
            Assert.Equal(ownerBefore, await Character(conn, s, s.OwnerID));
        }

        [PostgresFact]
        public async Task PlayerTrade_ReusingAVendorTradesOperationId_IsRefusedAndNothingMoves()
        {
            await using var conn = new NpgsqlConnection(ConnectionString);
            Scenario s = await OpenShop(conn);
            VendorTradeInput vendorTrade = await SellFor(conn, s, s.BuyerID, 5);
            Assert.True((await s.Shops.VendorTrade(s.CustomerGUID, vendorTrade, ownerToken: null)).Success);
            CharacterState buyerBefore = await Character(conn, s, s.BuyerID);
            CharacterState otherBefore = await Character(conn, s, s.OtherID);

            PlayerTradeResult result = await s.Shops.PlayerTrade(s.CustomerGUID,
                TradeOf(vendorTrade.OperationId, s, buyerBefore, otherBefore));

            Assert.False(result.Success);
            Assert.Equal("bad_request", result.ReasonCode);
            Assert.Equal(buyerBefore, await Character(conn, s, s.BuyerID));
            Assert.Equal(otherBefore, await Character(conn, s, s.OtherID));
        }

        [PostgresFact]
        public async Task CloseShop_ReusingTheCreateShopOperationId_IsRefusedAndTheShopStaysOpen()
        {
            // Both store the same result type, so only the recorded operation type tells them apart.
            await using var conn = new NpgsqlConnection(ConnectionString);
            Scenario s = await OpenShop(conn);

            PlayerShopResult result = await s.Shops.CloseShop(s.CustomerGUID, s.CreateOperationId, s.PlayerShopID, s.OwnerID);

            Assert.False(result.Success);
            Assert.Equal("bad_request", result.ReasonCode);
            Assert.Equal(new ShopState("open", Listed, 0), await Shop(conn, s));
        }

        [PostgresFact]
        public async Task SameOperationRetried_ReturnsTheStoredResultAndMovesNothingTwice()
        {
            await using var conn = new NpgsqlConnection(ConnectionString);
            Scenario s = await OpenShop(conn);

            VendorTradeInput sale = await SellFor(conn, s, s.BuyerID, 5);
            VendorTradeResult firstSale = await s.Shops.VendorTrade(s.CustomerGUID, sale, ownerToken: null);
            Assert.True(firstSale.Success, firstSale.ReasonCode);
            VendorTradeResult retriedSale = await s.Shops.VendorTrade(s.CustomerGUID, sale, ownerToken: null);
            Assert.True(retriedSale.Success, retriedSale.ReasonCode);
            Assert.Equal((firstSale.NewGold, firstSale.NewRevision), (retriedSale.NewGold, retriedSale.NewRevision));
            Assert.Equal(StartingGold + 5, (await Character(conn, s, s.BuyerID)).Gold);

            PlayerTradeInput trade = TradeOf(Guid.NewGuid(), s,
                await Character(conn, s, s.BuyerID), await Character(conn, s, s.OtherID));
            PlayerTradeResult firstTrade = await s.Shops.PlayerTrade(s.CustomerGUID, trade);
            Assert.True(firstTrade.Success, firstTrade.ReasonCode);
            CharacterState buyerTraded = await Character(conn, s, s.BuyerID);
            PlayerTradeResult retriedTrade = await s.Shops.PlayerTrade(s.CustomerGUID, trade);
            Assert.True(retriedTrade.Success, retriedTrade.ReasonCode);
            Assert.Equal((firstTrade.FirstNewGold, firstTrade.SecondNewGold), (retriedTrade.FirstNewGold, retriedTrade.SecondNewGold));
            Assert.Equal(buyerTraded, await Character(conn, s, s.BuyerID));

            PurchaseInput purchase = await PurchaseOf(conn, s, 1);
            Assert.True((await s.Shops.Purchase(s.CustomerGUID, purchase)).Success);
            PurchaseResult retriedPurchase = await s.Shops.Purchase(s.CustomerGUID, purchase);
            Assert.True(retriedPurchase.Success, retriedPurchase.ReasonCode);
            Assert.Equal(1, retriedPurchase.QuantityGranted);
            Assert.Equal(new ShopState("open", Listed - 1, UnitPrice), await Shop(conn, s));

            PlayerShopResult retriedCreate = await s.Shops.CreateShop(s.CustomerGUID, ShopOf(s.OwnerID, s.CreateOperationId));
            Assert.True(retriedCreate.Success, retriedCreate.ReasonCode);
            Assert.Equal(s.PlayerShopID, retriedCreate.PlayerShopID);
            Assert.Equal(1, await ShopCount(conn, s, s.OwnerID));

            Guid closeOperationId = Guid.NewGuid();
            Assert.True((await s.Shops.CloseShop(s.CustomerGUID, closeOperationId, s.PlayerShopID, s.OwnerID)).Success);
            PlayerShopResult retriedClose = await s.Shops.CloseShop(s.CustomerGUID, closeOperationId, s.PlayerShopID, s.OwnerID);
            Assert.True(retriedClose.Success, retriedClose.ReasonCode);

            Assert.True((await Confirm(conn, s, purchase.OperationId, s.BuyerID)).Success);
            var claim = new ClaimEscrowInput
            {
                OperationId = Guid.NewGuid(), PlayerShopID = s.PlayerShopID, OwnerCharacterID = s.OwnerID,
                ClaimGold = true, ExpectedRevision = (await Character(conn, s, s.OwnerID)).Revision, PostClaimInventory = new()
            };
            Assert.Equal(UnitPrice, (await s.Shops.ClaimEscrow(s.CustomerGUID, claim)).GoldClaimed);
            ClaimEscrowResult retriedClaim = await s.Shops.ClaimEscrow(s.CustomerGUID, claim);
            Assert.True(retriedClaim.Success, retriedClaim.ReasonCode);
            Assert.Equal(UnitPrice, retriedClaim.GoldClaimed);
            Assert.Equal(StartingGold + UnitPrice, (await Character(conn, s, s.OwnerID)).Gold);
        }

        [PostgresFact]
        public async Task AbandonedOperationId_IsStillAnsweredAbandoned()
        {
            await using var conn = new NpgsqlConnection(ConnectionString);
            Scenario s = await OpenShop(conn);
            ShopState shopBefore = await Shop(conn, s);
            CharacterState ownerBefore = await Character(conn, s, s.OwnerID);
            CharacterState buyerBefore = await Character(conn, s, s.BuyerID);
            CharacterState otherBefore = await Character(conn, s, s.OtherID);
            Guid abandoned = Guid.NewGuid();
            Assert.Equal("abandoned", (await s.Shops.AbandonOperation(s.CustomerGUID, abandoned)).State);

            VendorTradeInput sale = await SellFor(conn, s, s.BuyerID, 5);
            sale.OperationId = abandoned;
            PurchaseInput purchase = await PurchaseOf(conn, s, 1);
            purchase.OperationId = abandoned;

            Assert.Equal("abandoned", (await s.Shops.CreateShop(s.CustomerGUID, ShopOf(s.OtherID, abandoned))).ReasonCode);
            Assert.Equal("abandoned", (await s.Shops.Purchase(s.CustomerGUID, purchase)).ReasonCode);
            Assert.Equal("abandoned", (await s.Shops.CloseShop(s.CustomerGUID, abandoned, s.PlayerShopID, s.OwnerID)).ReasonCode);
            Assert.Equal("abandoned", (await s.Shops.ClaimEscrow(s.CustomerGUID, new ClaimEscrowInput
            {
                OperationId = abandoned, PlayerShopID = s.PlayerShopID, OwnerCharacterID = s.OwnerID,
                ClaimGold = true, ExpectedRevision = ownerBefore.Revision, PostClaimInventory = new()
            })).ReasonCode);
            Assert.Equal("abandoned", (await s.Shops.VendorTrade(s.CustomerGUID, sale, ownerToken: null)).ReasonCode);
            Assert.Equal("abandoned", (await s.Shops.PlayerTrade(s.CustomerGUID,
                TradeOf(abandoned, s, buyerBefore, otherBefore))).ReasonCode);

            Assert.Equal(shopBefore, await Shop(conn, s));
            Assert.Equal(ownerBefore, await Character(conn, s, s.OwnerID));
            Assert.Equal(buyerBefore, await Character(conn, s, s.BuyerID));
            Assert.Equal(otherBefore, await Character(conn, s, s.OtherID));
        }

        // Without this the race test could pass on CreateShop's own open-shop count and never reach the index.
        private static async Task WaitUntilBlockedBy(NpgsqlConnection conn, int blockerPid, Task blocked)
        {
            for (int attempt = 0; attempt < 200; attempt++)
            {
                Assert.False(blocked.IsCompleted, "CreateShop finished while the other open was still uncommitted.");
                if (await conn.ExecuteScalarAsync<bool>(@"SELECT EXISTS (SELECT 1 FROM pg_stat_activity
                        WHERE datname = current_database() AND @BlockerPid = ANY(pg_blocking_pids(pid)))",
                        new { BlockerPid = blockerPid }))
                    return;
                await Task.Delay(50);
            }
            throw new TimeoutException("CreateShop never waited on the other open.");
        }

        // Swaps the static logger. Every other test that replaces it is in this collection or in a non-parallel one.
        // Tests of other collections can log meanwhile, so look for the event, not for an otherwise empty log.
        private sealed class CapturedLog : ILogEventSink, IDisposable
        {
            private readonly ILogger _previous = Log.Logger;
            private readonly List<LogEvent> _events = new();

            public CapturedLog() => Log.Logger = new LoggerConfiguration().WriteTo.Sink(this).CreateLogger();

            public void Emit(LogEvent logEvent)
            {
                lock (_events) _events.Add(logEvent);
            }

            public LogEvent[] Events()
            {
                lock (_events) return _events.ToArray();
            }

            public void Dispose() => Log.Logger = _previous;
        }

        private sealed record CharacterState(int Gold, long Revision, string Items);

        private sealed record ShopState(string SaleStatus, int Stock, int ProceedsPending);

        private sealed class Scenario
        {
            public PlayerShopsRepository Shops;
            public Guid CustomerGUID;
            public int OwnerID;
            public int BuyerID;
            public int OtherID;
            public Guid CreateOperationId;
            public long PlayerShopID;
            public long PlayerShopItemID;
        }

        // An open shop with three swords for sale, a buyer with an empty bag and another character holding a bow.
        private async Task<Scenario> OpenShop(NpgsqlConnection conn)
        {
            Guid customerGUID = Guid.NewGuid();
            var s = new Scenario
            {
                Shops = new PlayerShopsRepository(Microsoft.Extensions.Options.Options.Create(new StorageOptions
                {
                    OWSDBBackend = "postgres", OWSDBConnectionString = ConnectionString
                })),
                CustomerGUID = customerGUID,
                OwnerID = await SeedCharacter(conn, customerGUID, "Owner", null),
                BuyerID = await SeedCharacter(conn, customerGUID, "Buyer", null),
                OtherID = await SeedCharacter(conn, customerGUID, "Other", "Bow"),
                CreateOperationId = Guid.NewGuid()
            };
            PlayerShopResult created = await s.Shops.CreateShop(customerGUID, ShopOf(s.OwnerID, s.CreateOperationId));
            Assert.True(created.Success, created.ReasonCode);
            s.PlayerShopID = created.PlayerShopID;
            s.PlayerShopItemID = await conn.ExecuteScalarAsync<long>(
                "SELECT PlayerShopItemID FROM PlayerShopItems WHERE PlayerShopID = @PlayerShopID", new { s.PlayerShopID });
            return s;
        }

        private static CreateShopInput ShopOf(int ownerID, Guid operationId) => new()
        {
            OperationId = operationId, OwnerCharacterID = ownerID, ShopName = "Checks Shop", ZoneName = "TestMap",
            ExpectedRevision = 0, OpeningFeeGold = 0, PostEscrowInventory = new(),
            Listings = new List<PlayerShopListingInput>
            {
                new() { ListingIndex = 0, ItemIDTag = "Sword", Quantity = Listed, UnitPriceGold = UnitPrice, TaxRateBps = 500 }
            }
        };

        private static async Task<PurchaseInput> PurchaseOf(NpgsqlConnection conn, Scenario s, int quantity) => new()
        {
            OperationId = Guid.NewGuid(), PlayerShopID = s.PlayerShopID, PlayerShopItemID = s.PlayerShopItemID,
            Quantity = quantity, BuyerCharacterID = s.BuyerID, ExpectedUnitPrice = UnitPrice,
            BuyerExpectedRevision = (await Character(conn, s, s.BuyerID)).Revision
        };

        private static async Task<SuccessAndErrorMessage> Confirm(NpgsqlConnection conn, Scenario s, Guid operationId, int characterID) =>
            await s.Shops.ConfirmDelivery(s.CustomerGUID, new ConfirmDeliveryInput
            {
                OperationId = operationId, BuyerCharacterID = characterID,
                ExpectedRevision = (await Character(conn, s, characterID)).Revision,
                PostDeliveryInventory = Bag("Sword")
            });

        private static async Task<VendorTradeInput> SellFor(NpgsqlConnection conn, Scenario s, int characterID, int gold) => new()
        {
            OperationId = Guid.NewGuid(), CharacterID = characterID, SellGoldTotal = gold, PostTradeInventory = new(),
            ExpectedRevision = (await Character(conn, s, characterID)).Revision
        };

        // The other character gives its bow to the buyer for 20 juri.
        private static PlayerTradeInput TradeOf(Guid operationId, Scenario s, CharacterState buyer, CharacterState other) => new()
        {
            OperationId = operationId,
            First = new PlayerTradeSide
            {
                CharacterID = s.BuyerID, ExpectedRevision = buyer.Revision, JuriGiven = 20, PostTradeInventory = Bag("Bow")
            },
            Second = new PlayerTradeSide { CharacterID = s.OtherID, ExpectedRevision = other.Revision, PostTradeInventory = new() }
        };

        private static List<UpdateCharacterInventory> Bag(string item) =>
            new() { new UpdateCharacterInventory { ItemIDTag = item, Quantity = 1, InSlotNumber = 0 } };

        private static async Task<CharacterState> Character(NpgsqlConnection conn, Scenario s, int characterID)
        {
            var key = new { s.CustomerGUID, CharacterID = characterID };
            int gold = await conn.ExecuteScalarAsync<int>(
                "SELECT Gold FROM Characters WHERE CustomerGUID = @CustomerGUID AND CharacterID = @CharacterID", key);
            long revision = await conn.ExecuteScalarAsync<long>(
                "SELECT EconomyRevision FROM Characters WHERE CustomerGUID = @CustomerGUID AND CharacterID = @CharacterID", key);
            IEnumerable<string> items = await conn.QueryAsync<string>(@"SELECT CII.ItemIDTag FROM CharInventoryItems CII
                JOIN CharInventory CI ON CI.CustomerGUID = CII.CustomerGUID AND CI.CharInventoryID = CII.CharInventoryID
                WHERE CI.CustomerGUID = @CustomerGUID AND CI.CharacterID = @CharacterID", key);
            return new CharacterState(gold, revision, string.Join(",", items.OrderBy(i => i)));
        }

        private static async Task<ShopState> Shop(NpgsqlConnection conn, Scenario s) => new(
            await conn.ExecuteScalarAsync<string>("SELECT SaleStatus FROM PlayerShops WHERE PlayerShopID = @PlayerShopID", new { s.PlayerShopID }),
            await conn.ExecuteScalarAsync<int>("SELECT QuantityRemainingForSale FROM PlayerShopItems WHERE PlayerShopID = @PlayerShopID", new { s.PlayerShopID }),
            await conn.ExecuteScalarAsync<int>("SELECT ProceedsGoldPending FROM PlayerShops WHERE PlayerShopID = @PlayerShopID", new { s.PlayerShopID }));

        private static Task<int> ShopCount(NpgsqlConnection conn, Scenario s, int ownerID) =>
            conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM PlayerShops WHERE CustomerGUID = @CustomerGUID AND OwnerCharacterID = @OwnerID",
                new { s.CustomerGUID, OwnerID = ownerID });

        private static Task<string> PurchaseState(NpgsqlConnection conn, Guid operationId) =>
            conn.ExecuteScalarAsync<string>("SELECT State FROM PlayerShopPurchases WHERE OperationId = @OperationId",
                new { OperationId = operationId });

        private static async Task<int> SeedCharacter(NpgsqlConnection conn, Guid customerGUID, string name, string item)
        {
            Guid userGUID = Guid.NewGuid();
            await conn.ExecuteAsync(@"INSERT INTO Users
                (UserGUID, CustomerGUID, FirstName, LastName, Email, PasswordHash, Role)
                VALUES (@UserGUID, @CustomerGUID, 'Test', 'User', @Email, 'x', 'Player')",
                new { UserGUID = userGUID, CustomerGUID = customerGUID, Email = $"{userGUID:N}@example.com" });
            int classID = await conn.ExecuteScalarAsync<int>(@"INSERT INTO Class (CustomerGUID, ClassName, StartingMapName, X, Y, Z)
                VALUES (@CustomerGUID, @ClassName, 'TestMap', 0, 0, 0) RETURNING ClassID",
                new { CustomerGUID = customerGUID, ClassName = "Class" + name });
            int characterID = await conn.ExecuteScalarAsync<int>(@"INSERT INTO Characters
                (CustomerGUID, UserGUID, CharName, X, Y, Z, ClassID, Gold)
                VALUES (@CustomerGUID, @UserGUID, @Name, 0, 0, 0, @ClassID, @Gold) RETURNING CharacterID",
                new { CustomerGUID = customerGUID, UserGUID = userGUID, Name = name, ClassID = classID, Gold = StartingGold });
            int inventoryID = await conn.ExecuteScalarAsync<int>(@"INSERT INTO CharInventory
                (CustomerGUID, CharacterID, InventoryName, InventorySize) VALUES (@CustomerGUID, @CharacterID, 'Bag', 16)
                RETURNING CharInventoryID", new { CustomerGUID = customerGUID, CharacterID = characterID });
            if (item != null)
            {
                await conn.ExecuteAsync(@"INSERT INTO CharInventoryItems
                    (CustomerGUID, CharInventoryID, ItemIDTag, Quantity, InSlotNumber)
                    VALUES (@CustomerGUID, @CharInventoryID, @Item, 1, 0)",
                    new { CustomerGUID = customerGUID, CharInventoryID = inventoryID, Item = item });
            }
            return characterID;
        }
    }
}
