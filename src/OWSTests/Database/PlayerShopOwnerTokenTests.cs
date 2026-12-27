using System;
using System.Collections.Generic;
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
    /// Issue #441: CreateShop, Purchase, ConfirmDelivery and ClaimEscrow re-check the owner token after they lock the
    /// Characters row, as PlayerTrade does (PlayerTradeOwnerTokenTests). The controller's check runs earlier, so an owner
    /// replaced in between must stop the action. They run through the request's Handle(), which has to pass the token on.
    /// Issue #442: ResolveUndelivered checks a token it is given the same way. The controller does not check it at all.
    /// </summary>
    public class PlayerShopOwnerTokenTests : IClassFixture<PostgresTestDatabases>
    {
        public enum ShopAction { CreateShop, Purchase, ConfirmDelivery, ClaimEscrow, ResolveUndelivered }

        private const int MapInstanceID = 1;
        private const int StartingGold = 100;
        private const int UnitPrice = 10;
        private const int Listed = 3;

        private readonly PostgresTestDatabases _databases;

        public PlayerShopOwnerTokenTests(PostgresTestDatabases databases) => _databases = databases;

        private string ConnectionString => _databases.ConnectionString(SchemaSource.Migrated);

        [PostgresTheory]
        [InlineData(ShopAction.CreateShop, false)]
        [InlineData(ShopAction.CreateShop, true)]
        [InlineData(ShopAction.Purchase, false)]
        [InlineData(ShopAction.Purchase, true)]
        [InlineData(ShopAction.ConfirmDelivery, false)]
        [InlineData(ShopAction.ConfirmDelivery, true)]
        [InlineData(ShopAction.ClaimEscrow, false)]
        [InlineData(ShopAction.ClaimEscrow, true)]
        [InlineData(ShopAction.ResolveUndelivered, false)]
        [InlineData(ShopAction.ResolveUndelivered, true)]
        public async Task OwnerReplacedDuringTheRowLockWait_IsRefusedAndNothingChanges(ShopAction action, bool handoverEnds)
        {
            await using var conn = new NpgsqlConnection(ConnectionString);
            Scenario s = await Prepare(conn, action);
            Guid oldToken = await Claim(s);
            Guid newToken = Guid.NewGuid();
            if (handoverEnds)
            {
                newToken = await Claim(s, expectHandover: true);
            }
            string before = await StoredState(conn, s.CustomerGUID);

            // The controller's check passes...
            Assert.False(await Owners().IsStaleOwnerWrite(s.CustomerGUID, s.CharacterID, oldToken));

            // ...then the action waits for the character row, and the old token stops being valid before it gets it.
            await using var claimConnection = new NpgsqlConnection(ConnectionString);
            await claimConnection.OpenAsync();
            await using NpgsqlTransaction claimTx = await claimConnection.BeginTransactionAsync();
            var key = new { s.CustomerGUID, s.CharacterID, NewToken = newToken };
            await claimConnection.ExecuteAsync(@"SELECT CharacterID FROM Characters
                WHERE CustomerGUID = @CustomerGUID AND CharacterID = @CharacterID FOR UPDATE", key, claimTx);

            Task<(bool Success, string Reason)> running = s.Run(oldToken);
            await WaitUntilBlockedBy(conn, claimConnection.ProcessID, running);

            await claimConnection.ExecuteAsync(handoverEnds
                ? @"UPDATE CharacterOwners SET PreviousOwnerUntil = clock_timestamp()
                    WHERE CustomerGUID = @CustomerGUID AND CharacterID = @CharacterID"
                : ReplaceOwnerSql, key, claimTx);
            await claimTx.CommitAsync();

            Assert.Equal((false, "stale_owner"), await running);
            Assert.Equal(before, await StoredState(conn, s.CustomerGUID));

            // Nothing was used up: the new owner can still do it.
            Assert.Equal((true, ""), await s.Run(newToken));
        }

        [PostgresTheory]
        [InlineData(ShopAction.CreateShop, false)]
        [InlineData(ShopAction.CreateShop, true)]
        [InlineData(ShopAction.Purchase, false)]
        [InlineData(ShopAction.Purchase, true)]
        [InlineData(ShopAction.ConfirmDelivery, false)]
        [InlineData(ShopAction.ConfirmDelivery, true)]
        [InlineData(ShopAction.ClaimEscrow, false)]
        [InlineData(ShopAction.ClaimEscrow, true)]
        [InlineData(ShopAction.ResolveUndelivered, false)]
        [InlineData(ShopAction.ResolveUndelivered, true)]
        public async Task CurrentOwnerOrReplacedOwnerDuringTheHandover_CommitsAndARetryStillSucceeds(ShopAction action, bool duringHandover)
        {
            await using var conn = new NpgsqlConnection(ConnectionString);
            Scenario s = await Prepare(conn, action);
            Guid token = await Claim(s);
            if (duringHandover)
            {
                await Claim(s, expectHandover: true);
            }
            string before = await StoredState(conn, s.CustomerGUID);

            Assert.Equal((true, ""), await s.Run(token));
            string committed = await StoredState(conn, s.CustomerGUID);
            Assert.NotEqual(before, committed);

            Assert.Equal((true, ""), await s.Run(token));
            Assert.Equal(committed, await StoredState(conn, s.CustomerGUID));

            // The committed answer comes before the owner check, so it does not depend on who owns the character now.
            await conn.ExecuteAsync(ReplaceOwnerSql, new { s.CustomerGUID, s.CharacterID, NewToken = Guid.NewGuid() });
            Assert.Equal((true, ""), await s.Run(token));
            Assert.Equal(committed, await StoredState(conn, s.CustomerGUID));
        }

        // Zone servers that do not send the token with a refund yet must keep getting it.
        [PostgresFact]
        public async Task RefundWithoutAnOwnerToken_IsNotChecked()
        {
            await using var conn = new NpgsqlConnection(ConnectionString);
            Scenario s = await Prepare(conn, ShopAction.ResolveUndelivered);
            await Claim(s);
            Assert.True(await BuyerGold() < StartingGold);

            Assert.Equal((true, ""), await s.Run(null));
            Assert.Equal(StartingGold, await BuyerGold());

            Task<int> BuyerGold() => conn.ExecuteScalarAsync<int>(@"SELECT Gold FROM Characters
                WHERE CustomerGUID = @CustomerGUID AND CharacterID = @CharacterID", new { s.CustomerGUID, s.CharacterID });
        }

        // What a claim with no handover (a relog after the lease lapsed) leaves behind.
        private const string ReplaceOwnerSql = @"UPDATE CharacterOwners SET OwnerToken = @NewToken, PreviousOwnerToken = NULL,
            PreviousOwnerUntil = NULL WHERE CustomerGUID = @CustomerGUID AND CharacterID = @CharacterID";

        private sealed class Scenario
        {
            public Guid CustomerGUID;
            public int CharacterID;
            public string CharacterName;
            // The action as its character's zone sends it. Every call is the same operation.
            public Func<Guid?, Task<(bool Success, string Reason)>> Run;
        }

        // Everything the action needs, done before anyone owns the characters: a shop selling three swords, plus for
        // ConfirmDelivery and ResolveUndelivered a paid sale and for ClaimEscrow a delivered sale and a closed shop.
        private async Task<Scenario> Prepare(NpgsqlConnection conn, ShopAction action)
        {
            Guid customerGUID = Guid.NewGuid();
            var customer = new HeaderCustomerGUID { CustomerGUID = customerGUID };
            int sellerID = await SeedCharacter(conn, customerGUID, "Seller", "Sword", Listed);
            int buyerID = await SeedCharacter(conn, customerGUID, "Buyer", "Bow", 1);

            Func<Guid?, Task<(bool, string)>> createShop = Operation(async (operationId, token) =>
            {
                var request = new CreateShopRequest
                {
                    OwnerToken = token,
                    Input = new CreateShopInput
                    {
                        OperationId = operationId, OwnerCharacterID = sellerID, ShopName = "Token Shop", ZoneName = "TestMap",
                        ExpectedRevision = 0, OpeningFeeGold = 5,
                        PostEscrowInventory = Bag(),
                        Listings = new List<PlayerShopListingInput>
                        {
                            new() { ListingIndex = 0, ItemIDTag = "Sword", Quantity = Listed, UnitPriceGold = UnitPrice, TaxRateBps = 500 }
                        }
                    }
                };
                request.SetData(Shops(), customer);
                PlayerShopResult result = await request.Handle();
                return (result.Success, result.ReasonCode);
            });
            if (action == ShopAction.CreateShop)
            {
                return ScenarioFor(sellerID, "Seller", createShop);
            }

            Assert.Equal((true, ""), await createShop(null));
            (long shopID, long shopItemID) = await conn.QuerySingleAsync<(long, long)>(@"SELECT I.PlayerShopID, I.PlayerShopItemID
                FROM PlayerShopItems I JOIN PlayerShops S ON S.PlayerShopID = I.PlayerShopID
                WHERE S.CustomerGUID = @CustomerGUID", new { CustomerGUID = customerGUID });

            Guid purchaseId = Guid.Empty;
            Func<Guid?, Task<(bool, string)>> purchase = Operation(async (operationId, token) =>
            {
                purchaseId = operationId;
                var request = new PurchaseRequest
                {
                    OwnerToken = token,
                    Input = new PurchaseInput
                    {
                        OperationId = operationId, PlayerShopID = shopID, PlayerShopItemID = shopItemID, Quantity = 1,
                        BuyerCharacterID = buyerID, ExpectedUnitPrice = UnitPrice, BuyerExpectedRevision = 0
                    }
                };
                request.SetData(Shops(), customer);
                PurchaseResult result = await request.Handle();
                return (result.Success, result.ReasonCode);
            });
            if (action == ShopAction.Purchase)
            {
                return ScenarioFor(buyerID, "Buyer", purchase);
            }

            Assert.Equal((true, ""), await purchase(null));
            if (action == ShopAction.ResolveUndelivered)
            {
                return ScenarioFor(buyerID, "Buyer", async token =>
                {
                    var request = new ResolveUndeliveredRequest { OperationId = purchaseId, OwnerToken = token };
                    request.SetData(Shops(), customer);
                    ResolveUndeliveredResult result = await request.Handle();
                    // A repeated refund is a success with the reason "restocked".
                    return (result.Success, result.Success ? "" : result.ReasonCode);
                });
            }

            Func<Guid?, Task<(bool, string)>> confirmDelivery = async token =>
            {
                var request = new ConfirmDeliveryRequest
                {
                    OwnerToken = token,
                    Input = new ConfirmDeliveryInput
                    {
                        OperationId = purchaseId, BuyerCharacterID = buyerID, ExpectedRevision = 1,
                        PostDeliveryInventory = Bag(("Bow", 1), ("Sword", 1))
                    }
                };
                request.SetData(Shops(), customer);
                SuccessAndErrorMessage result = await request.Handle();
                return (result.Success, result.ErrorMessage);
            };
            if (action == ShopAction.ConfirmDelivery)
            {
                return ScenarioFor(buyerID, "Buyer", confirmDelivery);
            }

            Assert.Equal((true, ""), await confirmDelivery(null));
            PlayerShopResult closed = await Shops().CloseShop(customerGUID, Guid.NewGuid(), shopID, sellerID);
            Assert.True(closed.Success, closed.ReasonCode);
            return ScenarioFor(sellerID, "Seller", Operation(async (operationId, token) =>
            {
                var request = new ClaimEscrowRequest
                {
                    OwnerToken = token,
                    Input = new ClaimEscrowInput
                    {
                        OperationId = operationId, PlayerShopID = shopID, OwnerCharacterID = sellerID, ExpectedRevision = 1,
                        ClaimGold = true, ClaimXp = true,
                        ClaimedItems = new List<ClaimItemInput> { new() { PlayerShopItemID = shopItemID, QuantityToReturn = Listed - 1 } },
                        PostClaimInventory = Bag(("Sword", Listed - 1))
                    }
                };
                request.SetData(Shops(), customer);
                ClaimEscrowResult result = await request.Handle();
                return (result.Success, result.ReasonCode);
            }));

            Scenario ScenarioFor(int characterID, string name, Func<Guid?, Task<(bool, string)>> run) => new()
            {
                CustomerGUID = customerGUID, CharacterID = characterID, CharacterName = name, Run = run
            };
        }

        private static Func<Guid?, Task<(bool, string)>> Operation(Func<Guid, Guid?, Task<(bool, string)>> send)
        {
            Guid operationId = Guid.NewGuid();
            return token => send(operationId, token);
        }

        private static List<UpdateCharacterInventory> Bag(params (string Item, int Quantity)[] items)
        {
            var bag = new List<UpdateCharacterInventory>();
            foreach ((string item, int quantity) in items)
            {
                bag.Add(new UpdateCharacterInventory { ItemIDTag = item, Quantity = quantity, InSlotNumber = bag.Count });
            }
            return bag;
        }

        private StorageOptions Storage() => new() { OWSDBBackend = "postgres", OWSDBConnectionString = ConnectionString };

        private CharacterOwnersRepository Owners() => new(Microsoft.Extensions.Options.Options.Create(Storage()));

        private PlayerShopsRepository Shops() => new(Microsoft.Extensions.Options.Options.Create(Storage()));

        private async Task<Guid> Claim(Scenario s, bool expectHandover = false)
        {
            ClaimCharacterResult claim = await Owners().ClaimByName(s.CustomerGUID, s.CharacterName, MapInstanceID);
            Assert.True(claim.Success, claim.ErrorMessage);
            Assert.Equal(expectHandover, claim.HandoverSeconds > 0);
            return claim.OwnerToken;
        }

        // Every row the actions can write, whole: characters, bags, shops, stock, purchases and operation records.
        private static async Task<string> StoredState(NpgsqlConnection conn, Guid customerGUID)
        {
            var rows = new List<string>();
            foreach (string source in new[]
                {
                    "Characters T WHERE T.CustomerGUID = @CustomerGUID",
                    "CharInventoryItems T WHERE T.CustomerGUID = @CustomerGUID",
                    "PlayerShops T WHERE T.CustomerGUID = @CustomerGUID",
                    "PlayerShopItems T WHERE T.PlayerShopID IN (SELECT PlayerShopID FROM PlayerShops WHERE CustomerGUID = @CustomerGUID)",
                    "PlayerShopPurchases T WHERE T.CustomerGUID = @CustomerGUID",
                    "PlayerShopOperations T WHERE T.CustomerGUID = @CustomerGUID"
                })
            {
                rows.AddRange(await conn.QueryAsync<string>($"SELECT to_jsonb(T)::text FROM {source} ORDER BY 1",
                    new { CustomerGUID = customerGUID }));
            }
            return string.Join("\n", rows);
        }

        // The action must be waiting for the row before the owner changes, or the test proves nothing about the race.
        private static async Task WaitUntilBlockedBy(NpgsqlConnection conn, int blockerPid, Task running)
        {
            for (int attempt = 0; attempt < 200; attempt++)
            {
                Assert.False(running.IsCompleted, "The action finished while the claim still held the character row lock.");
                if (await conn.ExecuteScalarAsync<bool>(@"SELECT EXISTS (SELECT 1 FROM pg_stat_activity
                    WHERE datname = current_database() AND @BlockerPid = ANY(pg_blocking_pids(pid)))", new { BlockerPid = blockerPid }))
                {
                    return;
                }
                await Task.Delay(50);
            }
            throw new TimeoutException("The action never blocked on the character row lock.");
        }

        private static async Task<int> SeedCharacter(NpgsqlConnection conn, Guid customerGUID, string name, string item, int quantity)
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
            await conn.ExecuteAsync(@"INSERT INTO CharInventoryItems (CustomerGUID, CharInventoryID, ItemIDTag, Quantity, InSlotNumber)
                VALUES (@CustomerGUID, @CharInventoryID, @Item, @Quantity, 0)",
                new { CustomerGUID = customerGUID, CharInventoryID = inventoryID, Item = item, Quantity = quantity });
            return characterID;
        }
    }
}
