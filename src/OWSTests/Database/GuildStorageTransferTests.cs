using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using Grpc.Core;
using GuildServiceApp.Protos;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using OWSCharacterPersistence.Requests.Characters;
using OWSData.Models.Composites;
using OWSData.Models.StoredProcs;
using OWSData.Repositories.Implementations.Postgres;
using OWSGuild.Service;
using OWSPublicAPI.Requests.Users;
using OWSShared.Grpc;
using OWSShared.Implementations;
using OWSShared.Options;
using Xunit;
using static OWSTests.Guild.GuildStorageTestDoubles;

namespace OWSTests.Database
{
    /// <summary>
    /// Code issue #188, end to end: GuildService on the real GuildStorageRepository, UsersRepository and the migrated
    /// schema. Guild G has members A and B; O is in guild H; N is in no guild. Every character has its own account, a
    /// live session that selected it, and its own bag, and the service resolves the caller through GetUserSession.
    /// </summary>
    [Collection(OWSTests.Grpc.SessionAuthEnvironmentCollection.Name)]
    public class GuildStorageTransferTests : IClassFixture<PostgresTestDatabases>, IDisposable
    {
        private const string Potion = "Item.Potion";
        private const string Sword = "Item.Sword";

        private readonly PostgresTestDatabases _databases;
        private readonly string _previous = Environment.GetEnvironmentVariable(GrpcSessionAuth.RequireSessionAuthVariable);

        public GuildStorageTransferTests(PostgresTestDatabases databases)
        {
            _databases = databases;
            Environment.SetEnvironmentVariable(GrpcSessionAuth.RequireSessionAuthVariable, "true");
        }

        public void Dispose() => Environment.SetEnvironmentVariable(GrpcSessionAuth.RequireSessionAuthVariable, _previous);

        [PostgresFact]
        public async Task NegativeWithdraw_IsRejected_AndStorageStaysAtTen()
        {
            var world = await World.Create(_databases);
            await world.Store(Potion, 10);

            var ex = await Assert.ThrowsAsync<RpcException>(() => world.Send("A", deposit: false, Potion, -5));
            Assert.Equal(StatusCode.InvalidArgument, ex.StatusCode);

            // The repository refuses it too, whoever calls it.
            GuildStorageTransferResult direct = await world.Repository.Transfer(world.Caller("A"), Guid.NewGuid(), world.G, false,
                new[] { new GuildStorageTransferItem { ItemIDTag = Potion, Quantity = -5, CustomData = "" } });
            Assert.False(direct.Success);
            Assert.Equal("bad_request", direct.ReasonCode);

            Assert.Equal(10, await world.Stored(Potion));
            Assert.Equal(0, await world.InBag("A", Potion));
        }

        [PostgresTheory]
        [InlineData("O", true)]
        [InlineData("O", false)]
        [InlineData("N", true)]
        [InlineData("N", false)]
        public async Task CharacterOutsideTheGuild_IsPermissionDenied_AndNothingMoves(string outsider, bool deposit)
        {
            var world = await World.Create(_databases);
            await world.Store(Potion, 10);
            await world.PutInBag(outsider, Potion, 7, slot: 0);

            var ex = await Assert.ThrowsAsync<RpcException>(() => world.Send(outsider, deposit, Potion, 5));

            Assert.Equal(StatusCode.PermissionDenied, ex.StatusCode);
            Assert.Equal(10, await world.Stored(Potion));
            Assert.Equal(7, await world.InBag(outsider, Potion));
        }

        /// <summary>
        /// Character names are unique per customer case-insensitively but not trimmed, so another account can own "A "
        /// beside guild member "A". Its session selects "A ". The transfer acts for the CharacterID the session resolved
        /// (exact name, same user) and never for a trimmed name, so it neither drains A's bag nor fills it.
        /// </summary>
        [PostgresTheory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AnotherAccountsCharacterNamedLikeAMemberButForSpaces_CannotUseTheMembersBagOrGuild(bool deposit)
        {
            var world = await World.Create(_databases);
            await world.AddCharacter("A ");
            await world.Store(Potion, 10);
            await world.PutInBag("A", Potion, 7, slot: 0);
            await world.PutInBag("A ", Potion, 7, slot: 0);

            var ex = await Assert.ThrowsAsync<RpcException>(() => world.Send("A ", deposit, Potion, 5));

            Assert.Equal(StatusCode.PermissionDenied, ex.StatusCode);
            Assert.Equal(10, await world.Stored(Potion));
            Assert.Equal(7, await world.InBag("A", Potion));
            Assert.Equal(7, await world.InBag("A ", Potion));
        }

        /// <summary>The repository checks the character against the user as well, so a caller cannot pair one account's
        /// user with another account's CharacterID.</summary>
        [PostgresFact]
        public async Task CharacterIDOfAnotherUser_IsRefusedByTheRepository_AndNothingMoves()
        {
            var world = await World.Create(_databases);
            await world.PutInBag("A", Potion, 7, slot: 0);
            GuildStorageCaller forged = world.Caller("A");
            forged.UserGUID = world.Caller("B").UserGUID;

            GuildStorageTransferResult result = await world.Repository.Transfer(forged, Guid.NewGuid(), world.G, true,
                new[] { new GuildStorageTransferItem { ItemIDTag = Potion, Quantity = 5, CustomData = "" } });

            Assert.False(result.Success);
            Assert.Equal("not_owner", result.ReasonCode);
            Assert.Equal(7, await world.InBag("A", Potion));
            Assert.Equal(0, await world.Stored(Potion));
            Assert.Null(await world.Repository.GetSnapshotForCharacter(forged));
        }

        [PostgresFact]
        public async Task DepositOfItemsTheCharacterDoesNotHold_IsRejected_AndNothingMoves()
        {
            var world = await World.Create(_databases);
            await world.PutInBag("A", Potion, 3, slot: 0);

            var notOwned = await Assert.ThrowsAsync<RpcException>(() => world.Send("A", deposit: true, Sword, 1));
            var tooMany = await Assert.ThrowsAsync<RpcException>(() => world.Send("A", deposit: true, Potion, 5));

            Assert.Equal(StatusCode.FailedPrecondition, notOwned.StatusCode);
            Assert.Equal(StatusCode.FailedPrecondition, tooMany.StatusCode);
            Assert.Equal(0, await world.Stored(Sword));
            Assert.Equal(0, await world.Stored(Potion));
            Assert.Equal(3, await world.InBag("A", Potion));
        }

        [PostgresFact]
        public async Task WithdrawBeyondTheStoredBalance_IsRejected_AndNothingMoves()
        {
            var world = await World.Create(_databases);
            await world.Store(Potion, 10);

            var ex = await Assert.ThrowsAsync<RpcException>(() => world.Send("A", deposit: false, Potion, 11));

            Assert.Equal(StatusCode.FailedPrecondition, ex.StatusCode);
            Assert.Equal(10, await world.Stored(Potion));
            Assert.Equal(0, await world.InBag("A", Potion));
        }

        [PostgresFact]
        public async Task WithdrawUpdate_ReachesOnlyTheGuildsRealMembers_EvenWhenRequestListsAnOutsider()
        {
            var world = await World.Create(_databases);
            await world.Store(Potion, 10);
            using var a = Register(world.Customer, world.Id("A"));
            using var b = Register(world.Customer, world.Id("B"));
            using var o = Register(world.Customer, world.Id("O"));
            using var n = Register(world.Customer, world.Id("N"));

            await world.Send("A", deposit: false, Potion, 4, claimedMembers: new[] { "O", "N" });

            Assert.Empty(await o.Delivered());
            Assert.Empty(await n.Delivered());
            foreach (var member in new[] { a, b })
            {
                GuildToSend update = Assert.Single(await member.Delivered());
                Assert.Equal(6, Assert.Single(update.GuildBank.GuildCurrentStoredItems).GuildItemQuantity);
                Assert.Equal(new[] { "A", "B" }, update.GuildMembers.Select(m => m.CharName));
            }

            Assert.Equal(6, await world.Stored(Potion));
            Assert.Equal(4, await world.InBag("A", Potion));
        }

        [PostgresFact]
        public async Task DepositAndWithdraw_MoveItemsBetweenBagAndPersistedStorage()
        {
            var world = await World.Create(_databases);
            await world.PutInBag("A", Potion, 3, slot: 0);
            await world.PutInBag("A", Potion, 4, slot: 2);
            await world.PutInBag("A", "Item.Herb", 1, slot: 1);
            long revisionBefore = await world.Revision("A");

            await world.Send("A", deposit: true, Potion, 5);

            // Debited in slot order: slot 0 emptied (row gone), slot 2 left with 2.
            Assert.Equal(new[] { (1, "Item.Herb", 1), (2, Potion, 2) }, await world.Bag("A"));
            Assert.Equal(5, await world.Stored(Potion));
            Assert.True(await world.Revision("A") > revisionBefore);

            // Storage is in the database now, so a fresh repository (a restarted service) still sees it.
            GuildStorageSnapshot reloaded = await new GuildStorageRepository(world.Options).GetSnapshotForCharacter(world.Caller("B"));
            Assert.Equal(world.G, reloaded.GuildGuid);
            Assert.Equal(5, Assert.Single(reloaded.StoredItems).Quantity);
            Assert.Equal(1, reloaded.StorageVersion);

            // Another member withdraws it into the lowest free slots of their own bag. The largest bag stack storage
            // took potions from held 4, so no withdrawn slot holds more than 4.
            await world.PutInBag("B", "Item.Herb", 1, slot: 0);
            await world.Send("B", deposit: false, Potion, 5);

            Assert.Equal(new[] { (0, "Item.Herb", 1), (1, Potion, 4), (2, Potion, 1) }, await world.Bag("B"));
            Assert.Equal(0, await world.Stored(Potion));
            Assert.Empty((await world.Repository.GetSnapshotForCharacter(world.Caller("A"))).StoredItems);
        }

        /// <summary>
        /// A zone server that may hold the character keeps its bag in memory and saves it whole, so a transfer then would
        /// be undone. Each sign that one does refuses the transfer before anything moves, and leaves the owner's token.
        /// </summary>
        [PostgresTheory]
        [InlineData("live_owner", true)]
        [InlineData("live_owner", false)]
        [InlineData("handover", true)]
        [InlineData("on_map_instance", false)]
        [InlineData("recent_position", true)]
        public async Task TransferWhileAZoneServerMayHoldTheCharacter_IsRefused_AndNothingMoves(string held, bool deposit)
        {
            var world = await World.Create(_databases);
            await world.PutInBag("A", Potion, 7, slot: 0);
            await world.Store(Potion, 10);
            Guid token = await world.Claim("A");
            switch (held)
            {
                case "live_owner":
                    break; // a claim counts as a confirmation
                case "handover":
                    await world.Execute(@"UPDATE CharacterOwners SET LastConfirmedAt = NOW() - INTERVAL '1 minute',
                            PreviousOwnerToken = @Other, PreviousOwnerUntil = NOW() + INTERVAL '20 seconds'
                        WHERE CustomerGUID = @Customer AND CharacterID = @CharacterID", new { Other = Guid.NewGuid() }, "A");
                    break;
                case "on_map_instance":
                    await world.EndSession("A", token);
                    await world.Execute(@"INSERT INTO CharOnMapInstance (CustomerGUID, CharacterID, MapInstanceID)
                        VALUES (@Customer, @CharacterID, 1)", null, "A");
                    break;
                case "recent_position":
                    await world.EndSession("A", token);
                    await world.Execute(@"INSERT INTO LivePositions (CustomerGUID, CharacterName, MapInstanceID, MapName, X, Y, Z, UpdatedAt)
                        VALUES (@Customer, 'a', 1, 'TestMap', 0, 0, 0, NOW())", null, "A");
                    break;
            }
            long revision = await world.Revision("A");

            var ex = await Assert.ThrowsAsync<RpcException>(() => world.Send("A", deposit, Potion, 3));

            Assert.Equal(StatusCode.FailedPrecondition, ex.StatusCode);
            Assert.Equal(7, await world.InBag("A", Potion));
            Assert.Equal(10, await world.Stored(Potion));
            Assert.Equal(revision, await world.Revision("A"));
            Assert.Equal(token, await world.OwnerToken("A"));
        }

        /// <summary>
        /// The reviewer's case. A zone server loaded A's bag under owner token T, and A has left the world, but T still
        /// writes (logout keeps it, so late saves land). After the transfer that copy tries every write it has: a currency
        /// save, which before this change advanced the shared revision without reloading the bag, then its pre-transfer
        /// bag by both bag-save paths, with no revision, the old one, and the fresh one it would adopt from that currency
        /// save. All are refused as stale_owner, so no deposit is re-minted and no withdrawal erased. A new claim loads
        /// the changed bag and saves normally.
        /// </summary>
        [PostgresTheory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ZoneCopyLoadedBeforeTheTransfer_CannotWriteAfterIt_EvenWithAFreshRevision(bool deposit)
        {
            var world = await World.Create(_databases);
            await world.PutInBag("A", Potion, 7, slot: 0);
            await world.Store(Potion, 10);
            Guid token = await world.Claim("A");
            List<UpdateCharacterInventory> zoneBag = await world.Snapshot("A");
            long loadedRevision = await world.Revision("A");
            await world.EndSession("A", token);

            await world.Send("A", deposit, Potion, 3);
            int bagAfter = deposit ? 4 : 10;
            int storedAfter = deposit ? 13 : 7;
            long revisionAfter = await world.Revision("A");
            Assert.True(revisionAfter > loadedRevision);

            UpdateCharacterCurrencyResponse currency = await world.CharactersRepository().UpdateCharacterCurrency(world.Customer, "A", 500, token, revisionAfter);
            Assert.False(currency.Success);
            Assert.Equal("stale_owner", currency.ReasonCode);
            Assert.Equal(revisionAfter, await world.Revision("A"));

            var lenient = new EconomyOptions { RequireExpectedRevision = false };
            foreach (long? sentRevision in new long?[] { null, loadedRevision, revisionAfter })
            {
                foreach (Guid? sentToken in new Guid?[] { token, null })
                {
                    UpdateCharacterInventoryResponse inventorySave = await world.InventorySave("A", zoneBag, sentRevision, lenient, sentToken).Handle();
                    UpdateCharacterDataResponse dataSave = await world.DataSave("A", zoneBag, sentRevision, lenient, sentToken).Handle();

                    Assert.False(inventorySave.Success);
                    Assert.Equal("stale_owner", inventorySave.ReasonCode);
                    Assert.Equal("stale_owner", dataSave.ReasonCode);
                }
            }
            Assert.Equal(bagAfter, await world.InBag("A", Potion));
            Assert.Equal(storedAfter, await world.Stored(Potion));

            Guid next = await world.Claim("A");
            List<UpdateCharacterInventory> loaded = await world.Snapshot("A");
            UpdateCharacterInventoryResponse save = await world.InventorySave("A", loaded, await world.Revision("A"), lenient, next).Handle();
            Assert.True(save.Success, save.ReasonCode);
            Assert.Equal(bagAfter, await world.InBag("A", Potion));
        }

        /// <summary>
        /// The same older zone copy through writers that replace a whole bag beside the saves: a player trade, a vendor
        /// trade and a dialogue reward claim, each with the fresh revision. All are refused as stale_owner
        /// and nothing moves, for the trade partner either. The next claim's combined save is written although its SaveSeq
        /// starts below the one the old copy had stored.
        /// </summary>
        [PostgresTheory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ZoneCopyLoadedBeforeTheTransfer_CannotTradeOrClaimARewardAfterIt(bool deposit)
        {
            var world = await World.Create(_databases);
            await world.PutInBag("A", Potion, 7, slot: 0);
            await world.PutInBag("B", Sword, 1, slot: 0);
            await world.Store(Potion, 10);
            Guid token = await world.Claim("A");
            Guid partnerToken = await world.Claim("B");
            List<UpdateCharacterInventory> zoneBag = await world.Snapshot("A");
            UpdateCharacterDataResponse oldSave = await world.CombinedSave("A", zoneBag, token, saveSeq: 1000);
            Assert.True(oldSave.Success, oldSave.ReasonCode);
            await world.EndSession("A", token);

            await world.Send("A", deposit, Potion, 3);
            int bagAfter = deposit ? 4 : 10;
            int storedAfter = deposit ? 13 : 7;
            long revisionAfter = await world.Revision("A");

            PlayerTradeResult trade = await new PlayerShopsRepository(world.Options).PlayerTrade(world.Customer, new PlayerTradeInput
            {
                OperationId = Guid.NewGuid(),
                First = new PlayerTradeSide
                {
                    CharacterID = world.Caller("A").CharacterID, ExpectedRevision = revisionAfter, OwnerToken = token,
                    PostTradeInventory = new List<UpdateCharacterInventory>()
                },
                Second = new PlayerTradeSide
                {
                    CharacterID = world.Caller("B").CharacterID, ExpectedRevision = await world.Revision("B"), OwnerToken = partnerToken,
                    PostTradeInventory = zoneBag
                }
            });
            Assert.False(trade.Success);
            Assert.Equal("stale_owner", trade.ReasonCode);

            VendorTradeResult vendor = await new PlayerShopsRepository(world.Options).VendorTrade(world.Customer, new VendorTradeInput
            {
                OperationId = Guid.NewGuid(),
                CharacterID = world.Caller("A").CharacterID,
                ExpectedRevision = revisionAfter,
                PostTradeInventory = zoneBag
            }, token);
            Assert.False(vendor.Success);
            Assert.Equal("stale_owner", vendor.ReasonCode);

            UpdateCharacterDataResponse reward = await world.CharactersRepository().CommitRewardClaim(world.Customer, "A", Guid.NewGuid(),
                zoneBag, new List<UpdateCharacterQuest>(), "CharacterPersistentData", "claimed", token, revisionAfter, saveSeq: 1001);
            Assert.False(reward.Success);
            Assert.Equal("stale_owner", reward.ReasonCode);

            Assert.Equal(revisionAfter, await world.Revision("A"));
            Assert.Equal(bagAfter, await world.InBag("A", Potion));
            Assert.Equal(storedAfter, await world.Stored(Potion));
            Assert.Equal(0, await world.InBag("B", Potion));
            Assert.Equal(1, await world.InBag("B", Sword));

            Guid next = await world.Claim("A");
            UpdateCharacterDataResponse save = await world.CombinedSave("A", await world.Snapshot("A"), next, saveSeq: 1);
            Assert.True(save.Success, save.ReasonCode);
            Assert.Equal("", save.ReasonCode);
            Assert.Equal(bagAfter, await world.InBag("A", Potion));
        }

        /// <summary>
        /// A character nobody has claimed takes any token's saves. The transfer gives it an owner nobody holds, so a
        /// token-less copy of the pre-transfer bag (a build from before owner tokens) cannot be saved over it either.
        /// </summary>
        [PostgresFact]
        public async Task CharacterNobodyClaimed_IsFencedByTheTransferToo()
        {
            var world = await World.Create(_databases);
            await world.PutInBag("A", Potion, 7, slot: 0);
            List<UpdateCharacterInventory> zoneBag = await world.Snapshot("A");
            Assert.Null(await world.OwnerToken("A"));

            await world.Send("A", deposit: true, Potion, 5);

            Assert.NotNull(await world.OwnerToken("A"));
            var lenient = new EconomyOptions { RequireExpectedRevision = false };
            UpdateCharacterInventoryResponse save = await world.InventorySave("A", zoneBag, await world.Revision("A"), lenient).Handle();
            Assert.Equal("stale_owner", save.ReasonCode);
            Assert.Equal(2, await world.InBag("A", Potion));
            Assert.Equal(5, await world.Stored(Potion));
        }

        /// <summary>
        /// The transfer committed but its response never arrived, so the client retries the same transfer ID. The retry
        /// succeeds without moving anything, bumping either version or notifying anyone again, even though A has since
        /// entered the world.
        /// </summary>
        [PostgresTheory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task RetryOfACommittedTransfer_ReturnsItsOutcome_AndMovesNothingAgain(bool deposit)
        {
            var world = await World.Create(_databases);
            await world.PutInBag("A", Potion, 10, slot: 0);
            await world.Store(Potion, 10);
            using var b = Register(world.Customer, world.Id("B"));
            GuildToSend request = StorageMessage(world.Customer, world.G, deposit, Potion, 4);

            await world.Service().SendGuildMsg(request, world.Context("A"));
            var bag = await world.Bag("A");
            int stored = await world.Stored(Potion);
            long revision = await world.Revision("A");
            long storageVersion = await world.StorageVersion();
            await world.Execute(@"INSERT INTO CharOnMapInstance (CustomerGUID, CharacterID, MapInstanceID)
                VALUES (@Customer, @CharacterID, 1)", null, "A");

            await world.Service().SendGuildMsg(request.Clone(), world.Context("A"));
            GuildStorageTransferResult direct = await world.Repository.Transfer(world.Caller("A"),
                Guid.Parse(request.GuildBank.GuildStorageTransferId), world.G, deposit,
                new[] { new GuildStorageTransferItem { ItemIDTag = Potion, Quantity = 4, CustomData = "" } });

            Assert.True(direct.Success);
            Assert.True(direct.Replayed);
            Assert.Equal(revision, direct.NewEconomyRevision);
            Assert.Equal(bag, await world.Bag("A"));
            Assert.Equal(stored, await world.Stored(Potion));
            Assert.Equal(deposit ? 14 : 6, stored);
            Assert.Equal(revision, await world.Revision("A"));
            Assert.Equal(storageVersion, await world.StorageVersion());
            Assert.Single(await b.Delivered());
        }

        /// <summary>A used transfer ID names that transfer only: a different one under it is refused and moves nothing.</summary>
        [PostgresTheory]
        [InlineData(true, 5)]   // same direction, another quantity
        [InlineData(false, 4)]  // same quantity, the other direction
        public async Task TransferIdReusedForADifferentTransfer_IsAlreadyExists_AndNothingMoves(bool secondDeposit, int secondQuantity)
        {
            var world = await World.Create(_databases);
            await world.PutInBag("A", Potion, 10, slot: 0);
            await world.Store(Potion, 10);
            GuildToSend first = StorageMessage(world.Customer, world.G, true, Potion, 4);
            await world.Service().SendGuildMsg(first, world.Context("A"));
            long storageVersion = await world.StorageVersion();

            GuildToSend second = StorageMessage(world.Customer, world.G, secondDeposit, Potion, secondQuantity);
            second.GuildBank.GuildStorageTransferId = first.GuildBank.GuildStorageTransferId;
            var ex = await Assert.ThrowsAsync<RpcException>(() => world.Service().SendGuildMsg(second, world.Context("A")));

            Assert.Equal(StatusCode.AlreadyExists, ex.StatusCode);
            Assert.Equal(6, await world.InBag("A", Potion));
            Assert.Equal(14, await world.Stored(Potion));
            Assert.Equal(storageVersion, await world.StorageVersion());
        }

        /// <summary>
        /// A and A2 are on one account and both in G. A's transfer commits but its response is lost, the player selects A2
        /// on the same session, and the client retries the identical request. It must not run again for A2: the receipt
        /// belongs to the account, also after A itself is deleted. Back on A, the retry gets A's outcome.
        /// </summary>
        [PostgresTheory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task RetryAfterTheSessionSwitchedCharacters_IsRefused_AndMovesNothing(bool deposit)
        {
            var world = await World.Create(_databases);
            await world.AddCharacter("A2", accountOf: "A");
            await world.JoinG("A2");
            await world.PutInBag("A", Potion, 10, slot: 0);
            await world.PutInBag("A2", Potion, 10, slot: 0);
            await world.Store(Potion, 10);
            GuildToSend request = StorageMessage(world.Customer, world.G, deposit, Potion, 4);
            await world.Service().SendGuildMsg(request, world.Context("A"));
            int stored = await world.Stored(Potion);
            long storageVersion = await world.StorageVersion();
            var bagOfA = await world.Bag("A");

            await world.SelectCharacter("A2");
            var ex = await Assert.ThrowsAsync<RpcException>(() => world.Service().SendGuildMsg(request.Clone(), world.Context("A")));
            Assert.Equal(StatusCode.AlreadyExists, ex.StatusCode);

            await world.SelectCharacter("A");
            await world.Service().SendGuildMsg(request.Clone(), world.Context("A"));
            Assert.Equal(bagOfA, await world.Bag("A"));

            await world.DeleteCharacter("A");
            await world.SelectCharacter("A2");
            ex = await Assert.ThrowsAsync<RpcException>(() => world.Service().SendGuildMsg(request.Clone(), world.Context("A")));
            Assert.Equal(StatusCode.AlreadyExists, ex.StatusCode);

            Assert.Equal(10, await world.InBag("A2", Potion));
            Assert.Equal(stored, await world.Stored(Potion));
            Assert.Equal(storageVersion, await world.StorageVersion());
        }

        /// <summary>
        /// The same transfer ID for two characters of one account at once: neither sees the other's receipt first, so the
        /// second to write one is refused by the receipt key and rolled back.
        /// </summary>
        [PostgresFact]
        public async Task SameTransferIdForTwoCharactersOfOneAccountAtOnce_CommitsOnce()
        {
            var world = await World.Create(_databases);
            await world.AddCharacter("A2", accountOf: "A");
            await world.JoinG("A2");
            await world.Store(Potion, 10);

            // Both wait on the guild row, past their receipt reads, until it is released.
            Task<GuildStorageTransferResult>[] transfers = null;
            var transferID = Guid.NewGuid();
            await world.WhileGuildIsLocked(async waiting =>
            {
                transfers = new[] { "A", "A2" }.Select(name => world.Repository.Transfer(world.Caller(name), transferID, world.G, false,
                    new[] { new GuildStorageTransferItem { ItemIDTag = Potion, Quantity = 4, CustomData = "" } })).ToArray();
                await waiting(2);
            });
            GuildStorageTransferResult[] results = await Task.WhenAll(transfers);

            Assert.Equal("transfer_id_reused", Assert.Single(results, r => !r.Success).ReasonCode);
            Assert.False(Assert.Single(results, r => r.Success).Replayed);
            Assert.Equal(6, await world.Stored(Potion));
            Assert.Equal(4, await world.InBag("A", Potion) + await world.InBag("A2", Potion));
        }

        /// <summary>A receipt belongs to the account that made the transfer; another member's same ID is its own transfer.</summary>
        [PostgresFact]
        public async Task TransferIds_AreScopedToTheCallersAccount()
        {
            var world = await World.Create(_databases);
            await world.PutInBag("A", Potion, 10, slot: 0);
            await world.PutInBag("B", Potion, 10, slot: 0);
            GuildToSend fromA = StorageMessage(world.Customer, world.G, true, Potion, 4);
            await world.Service().SendGuildMsg(fromA, world.Context("A"));

            GuildToSend fromB = StorageMessage(world.Customer, world.G, true, Potion, 4);
            fromB.GuildBank.GuildStorageTransferId = fromA.GuildBank.GuildStorageTransferId;
            await world.Service().SendGuildMsg(fromB, world.Context("B"));

            Assert.Equal(6, await world.InBag("A", Potion));
            Assert.Equal(6, await world.InBag("B", Potion));
            Assert.Equal(8, await world.Stored(Potion));
        }

        /// <summary>Only the character a transfer touched is fenced; everyone else keeps saving as before.</summary>
        [PostgresFact]
        public async Task CharacterThatNeverUsedStorage_StillSavesWithoutARevision()
        {
            var world = await World.Create(_databases);
            await world.PutInBag("A", Potion, 7, slot: 0);
            await world.Send("A", deposit: true, Potion, 5);
            await world.PutInBag("B", Potion, 3, slot: 0);

            var lenient = new EconomyOptions { RequireExpectedRevision = false };
            UpdateCharacterInventoryResponse save = await world.InventorySave("B", await world.Snapshot("B"), null, lenient).Handle();

            Assert.True(save.Success, save.ReasonCode);
        }

        [PostgresFact]
        public async Task WithdrawIntoAFullBag_IsRejected_AndNothingMoves()
        {
            var world = await World.Create(_databases);
            await world.FillBag("A");
            await world.PutInBag("A", Sword, 1, slot: 1000); // equipped: not a bag slot, and no room for one
            await world.Store(Potion, 10);
            var bagBefore = await world.Bag("A");

            var ex = await Assert.ThrowsAsync<RpcException>(() => world.Send("A", deposit: false, Potion, 1));

            Assert.Equal(StatusCode.FailedPrecondition, ex.StatusCode);
            Assert.Equal(10, await world.Stored(Potion));
            Assert.Equal(bagBefore, await world.Bag("A"));
        }

        [PostgresFact]
        public async Task WithdrawThatOnlyPartlyFits_MovesNothing()
        {
            var world = await World.Create(_databases);
            await world.FillBag("A", 57); // one slot free
            await world.Store("Item.Elixir", 5);
            await world.Store(Potion, 10);
            var bagBefore = await world.Bag("A");

            GuildToSend message = StorageMessage(world.Customer, world.G, false, "Item.Elixir", 2);
            message.GuildBank.GuildStorageItems.Add(new GuildStorageItem { GuildItemId = Potion, GuildItemQuantity = 3, GuildItemCustomData = "" });
            var ex = await Assert.ThrowsAsync<RpcException>(() => world.Service().SendGuildMsg(message, world.Context("A")));

            Assert.Equal(StatusCode.FailedPrecondition, ex.StatusCode);
            Assert.Equal(5, await world.Stored("Item.Elixir"));
            Assert.Equal(10, await world.Stored(Potion));
            Assert.Equal(bagBefore, await world.Bag("A"));
        }

        /// <summary>Two identified items need two slots; with one free the whole withdrawal is refused.</summary>
        [PostgresFact]
        public async Task WithdrawOfDistinctItemsNeedingMoreSlotsThanAreFree_MovesNothing()
        {
            var world = await World.Create(_databases);
            await world.FillBag("A", 99); // one slot free
            await world.Store(Sword, 1, instanceId: Guid.NewGuid());
            await world.Store(Sword, 1, instanceId: Guid.NewGuid());
            var bagBefore = await world.Bag("A");

            var ex = await Assert.ThrowsAsync<RpcException>(() => world.Send("A", deposit: false, Sword, 2));

            Assert.Equal(StatusCode.FailedPrecondition, ex.StatusCode);
            Assert.Equal(2, await world.Stored(Sword));
            Assert.Equal(bagBefore, await world.Bag("A"));
        }

        /// <summary>
        /// The zone server's bag has 100 slots whatever CharInventory.InventorySize says (character creation seeds a
        /// legacy 16 there). A deposit takes stacks from slots 16 to 99; a row past the bag is never taken.
        /// </summary>
        [PostgresFact]
        public async Task Deposit_TakesFromEveryBagSlot_NotOnlyTheFirstSixteen()
        {
            var world = await World.Create(_databases);
            await world.PutInBag("A", Potion, 2, slot: 16);
            await world.PutInBag("A", Potion, 3, slot: 99);
            await world.PutInBag("A", Potion, 4, slot: 100); // past the bag

            var tooMany = await Assert.ThrowsAsync<RpcException>(() => world.Send("A", deposit: true, Potion, 6));
            Assert.Equal(StatusCode.FailedPrecondition, tooMany.StatusCode);

            await world.Send("A", deposit: true, Potion, 5);

            Assert.Equal(new[] { (100, Potion, 4) }, await world.Bag("A"));
            Assert.Equal(5, await world.Stored(Potion));
        }

        /// <summary>
        /// The zone server moves a row saved outside the bag into a free slot when it loads the bag, so a withdrawal that
        /// took the last free slot would leave 101 rows for 100 slots and one item would be lost. Withdrawals wait until
        /// the zone server has saved that row inside the bag; deposits still work. Slot 1013 is past the last equipment slot,
        /// so the zone server cannot equip that row and moves it into the bag as well.
        /// </summary>
        [PostgresTheory]
        [InlineData(1013)]
        [InlineData(100)]
        [InlineData(999)]
        [InlineData(-1)]
        public async Task Withdraw_WhileARowLiesOutsideTheBag_IsRejected_AndNothingMoves(int displacedSlot)
        {
            var world = await World.Create(_databases);
            await world.FillBag("A", 57); // 99 slots taken
            await world.PutInBag("A", Sword, 1, slot: displacedSlot, instanceId: Guid.NewGuid());
            await world.Store(Potion, 10);
            var bagBefore = await world.Bag("A");

            var ex = await Assert.ThrowsAsync<RpcException>(() => world.Send("A", deposit: false, Potion, 1));

            Assert.Equal(StatusCode.FailedPrecondition, ex.StatusCode);
            Assert.Equal(10, await world.Stored(Potion));
            Assert.Equal(bagBefore, await world.Bag("A"));

            // The zone server loaded the bag and saved the row in the free slot; another slot is free again.
            await world.Execute(@"DELETE FROM CharInventoryItems WHERE InSlotNumber = 0 AND CharInventoryID IN
                (SELECT CharInventoryID FROM CharInventory WHERE CustomerGUID = @Customer AND CharacterID = @CharacterID)", null, "A");
            await world.Execute(@"UPDATE CharInventoryItems SET InSlotNumber = 57 WHERE InSlotNumber = @Slot AND CharInventoryID IN
                (SELECT CharInventoryID FROM CharInventory WHERE CustomerGUID = @Customer AND CharacterID = @CharacterID)",
                new { Slot = displacedSlot }, "A");
            await world.Send("A", deposit: false, Potion, 1);
            Assert.Contains((0, Potion, 1), await world.Bag("A"));
        }

        /// <summary>
        /// On load the zone server moves an equipped item that no longer fits its equipment slot into the bag, and the
        /// backend cannot tell which do. A withdrawal of any number of stacks therefore leaves a slot free per equipped item.
        /// </summary>
        [PostgresFact]
        public async Task Withdraw_LeavesABagSlotFreeForEachEquippedItem()
        {
            var world = await World.Create(_databases);
            await world.FillBag("A", 57, 58, 59);
            await world.PutInBag("A", Sword, 1, slot: 1000);
            await world.PutInBag("A", "Item.Brooch", 1, slot: 1012);
            await world.Store("Item.Elixir", 5);
            await world.Store(Potion, 10);
            var bagBefore = await world.Bag("A");

            GuildToSend twoStacks = StorageMessage(world.Customer, world.G, false, "Item.Elixir", 1);
            twoStacks.GuildBank.GuildStorageItems.Add(new GuildStorageItem { GuildItemId = Potion, GuildItemQuantity = 1, GuildItemCustomData = "" });
            var ex = await Assert.ThrowsAsync<RpcException>(() => world.Service().SendGuildMsg(twoStacks, world.Context("A")));
            Assert.Equal(StatusCode.FailedPrecondition, ex.StatusCode);
            Assert.Equal(5, await world.Stored("Item.Elixir"));
            Assert.Equal(10, await world.Stored(Potion));
            Assert.Equal(bagBefore, await world.Bag("A"));

            await world.Send("A", deposit: false, Potion, 1);
            Assert.Contains((57, Potion, 1), await world.Bag("A"));

            // Slots 58 and 59 are for the two equipped items.
            ex = await Assert.ThrowsAsync<RpcException>(() => world.Send("A", deposit: false, Potion, 1));
            Assert.Equal(StatusCode.FailedPrecondition, ex.StatusCode);
            Assert.Equal(9, await world.Stored(Potion));
        }

        /// <summary>
        /// The game keeps the player's lock in CustomData and never trades, sells or drops a locked item. Naming that
        /// CustomData exactly does not get the item into storage either; the same item unlocked still goes.
        /// </summary>
        [PostgresFact]
        public async Task DepositOfALockedItem_IsRejected_AndNothingMoves()
        {
            const string locked = "{\"bLocked\":true,\"refinementLevel\":7,\"starLevel\":0,\"bDamaged\":false,\"equippedCards\":[],\"ammoUsed\":0}";
            string unlocked = locked.Replace("true", "false");
            var world = await World.Create(_databases);
            await world.PutInBag("A", Sword, 1, slot: 0, instanceId: Guid.NewGuid(), customData: locked);
            await world.PutInBag("A", Sword, 1, slot: 1, instanceId: Guid.NewGuid(), customData: unlocked);
            var bagBefore = await world.Bag("A");

            GuildToSend message = StorageMessage(world.Customer, world.G, true, Sword, 1);
            message.GuildBank.GuildStorageItems[0].GuildItemCustomData = locked;
            var ex = await Assert.ThrowsAsync<RpcException>(() => world.Service().SendGuildMsg(message, world.Context("A")));

            Assert.Equal(StatusCode.FailedPrecondition, ex.StatusCode);
            Assert.Contains("locked", ex.Status.Detail);
            Assert.Equal(bagBefore, await world.Bag("A"));
            Assert.Equal(0, await world.Stored(Sword));

            message.GuildBank.GuildStorageItems[0].GuildItemCustomData = unlocked;
            await world.Service().SendGuildMsg(message, world.Context("A"));
            Assert.Equal(new[] { (0, Sword, 1) }, await world.Bag("A"));
            Assert.Equal(1, await world.Stored(Sword));
        }

        /// <summary>
        /// The bag loads the items of every CharInventory row the character has, and the whole-bag saves refuse a character
        /// with more than one (#366). A transfer into or out of only the first row could fill a slot the other row already
        /// uses, so both directions are refused and nothing moves.
        /// </summary>
        [PostgresTheory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Transfer_ForACharacterWithTwoCharInventoryRows_IsRejected_AndNothingMoves(bool deposit)
        {
            var world = await World.Create(_databases);
            await world.PutInBag("A", Potion, 5, slot: 1);
            await world.Store(Potion, 10);
            await world.Execute(@"WITH second AS (
                    INSERT INTO CharInventory (CustomerGUID, CharacterID, InventoryName, InventorySize)
                    VALUES (@Customer, @CharacterID, 'Storage', 16) RETURNING CharInventoryID)
                INSERT INTO CharInventoryItems (CustomerGUID, CharInventoryID, ItemIDTag, Quantity, InSlotNumber, CustomData)
                SELECT @Customer, CharInventoryID, 'Item.Herb', 1, 0, '' FROM second", null, "A");
            var bagBefore = await world.Bag("A");

            var ex = await Assert.ThrowsAsync<RpcException>(() => world.Send("A", deposit, Potion, 1));

            Assert.Equal(StatusCode.FailedPrecondition, ex.StatusCode);
            Assert.Equal(10, await world.Stored(Potion));
            Assert.Equal(bagBefore, await world.Bag("A"));
        }

        /// <summary>
        /// The Postgres schema has none of the routines the legacy guild messages call, so creating a guild, adding a
        /// member and adding abilities all fail. A failed change reaches the caller as an error and is announced to nobody,
        /// whoever the request names.
        /// </summary>
        [PostgresTheory]
        [InlineData(GuildAction.MessageTypeCreate)]
        [InlineData(GuildAction.MessageTypeAdd)]
        [InlineData(GuildAction.MessageTypeAbility)]
        public async Task LegacyGuildChangeThatFails_IsAnErrorToTheCaller_AndIsAnnouncedToNobody(GuildAction action)
        {
            var world = await World.Create(_databases);
            using var b = Register(world.Customer, world.Id("B"), "B");
            var request = new GuildToSend
            {
                CustomerGuid = world.Customer.ToString(),
                GuildAction = action,
                GuildInfo = new GuildInfo { GuildGuid = world.G.ToString("N"), GuildName = "Forged" },
                GuildAbility = new GuildAbility { GuildAbilities = { 1 } }
            };
            request.GuildMembers.Add(new GuildMemberInfo { CharName = "B", CharGuid = Guid.NewGuid().ToString() });

            await Assert.ThrowsAsync<PostgresException>(() => world.Service().SendGuildMsg(request, world.Context("O")));

            Assert.Empty(await b.Delivered());
        }

        /// <summary>With slots 0 to 15 taken, a withdrawal goes into slot 16 rather than finding the bag full.</summary>
        [PostgresFact]
        public async Task Withdraw_WithTheFirstSixteenSlotsTaken_GoesIntoSlotSixteen()
        {
            var world = await World.Create(_databases);
            await world.FillBag("A", Enumerable.Range(16, 84).ToArray());
            await world.PutInBag("A", Sword, 1, slot: 1000); // equipped, untouched
            await world.Store(Potion, 3);

            await world.Send("A", deposit: false, Potion, 3);

            Assert.Contains((16, Potion, 3), await world.Bag("A"));
            Assert.Contains((1000, Sword, 1), await world.Bag("A"));
            Assert.Equal(18, (await world.Bag("A")).Length);
            Assert.Equal(0, await world.Stored(Potion));
        }

        /// <summary>
        /// A zone server stopped confirming A, so A's lease has run out, but it still holds its token and its bag. Its
        /// CheckOwners renewal arrives after the transfer read the expired lease and before the transfer fenced the
        /// token. The transfer holds the owner row from that read to its commit, so the renewal waits, then renews
        /// nothing and reports the token as stale: the zone server never gets a fresh lease to trade or drop from the
        /// bag the transfer just changed.
        /// </summary>
        [PostgresTheory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task LeaseRenewal_ArrivingDuringATransfer_WaitsForTheFence_AndFindsItsTokenStale(bool deposit)
        {
            var world = await World.Create(_databases);
            await world.PutInBag("A", Potion, 7, slot: 0);
            await world.Store(Potion, 10);
            Guid token = await world.Claim("A");
            await world.Execute(@"UPDATE CharacterOwners SET LastConfirmedAt = NOW() - INTERVAL '1 minute'
                WHERE CustomerGUID = @Customer AND CharacterID = @CharacterID", null, "A");

            // The guild row is the first lock the transfer takes after its lease check; holding it stops the transfer
            // between that check and the fence.
            await using var blocker = new NpgsqlConnection(world.ConnectionString);
            await blocker.OpenAsync();
            await using NpgsqlTransaction blockerTx = await blocker.BeginTransactionAsync();
            await blocker.ExecuteAsync("SELECT GuildID FROM Guild WHERE CustomerGUID = @Customer AND GuildID = @GuildID FOR UPDATE",
                new { world.Customer, GuildID = world.GuildIdG }, blockerTx);
            int blockerPid = await blocker.ExecuteScalarAsync<int>("SELECT pg_backend_pid()", transaction: blockerTx);

            Task transfer = world.Send("A", deposit, Potion, 3);
            int transferPid = await world.BlockedBy(blockerPid, transfer);

            Task<List<StaleCharacterOwner>> renewal = new CharacterOwnersRepository(world.Options).GetStaleOwners(world.Customer,
                new[] { new CharacterOwnerCheck { CharacterName = "A", OwnerToken = token } });
            await world.BlockedBy(transferPid, renewal);

            await blockerTx.RollbackAsync();
            await transfer;
            List<StaleCharacterOwner> stale = await renewal;

            Assert.Equal(token, Assert.Single(stale).OwnerToken);
            Assert.NotEqual(token, await world.OwnerToken("A"));
            Assert.Null(await world.LastConfirmed("A"));
            Assert.Equal(deposit ? 4 : 10, await world.InBag("A", Potion));
        }

        /// <summary>
        /// A backup taken before a transfer holds the bag from before it. Restoring it would re-mint a deposit (storage
        /// still holds the items) or erase a withdrawal (storage already gave them up), so the restore is refused and
        /// nothing changes. The count it compares is on the character, so pruned receipts do not lift the refusal.
        /// </summary>
        [PostgresTheory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task RestoreFromABackupBeforeATransfer_IsRefused_AndBagAndStorageStay(bool deposit)
        {
            const string dump = "openworldserver-20261130T120000Z.dump";
            var world = await World.Create(_databases);
            await world.PutInBag("A", Potion, 7, slot: 0);
            await world.Store(Potion, 10);
            CharacterRestoreRepository restore = await world.BackupToStaging(_databases, "A", dump);

            await world.Send("A", deposit, Potion, 3);
            var bag = await world.Bag("A");
            int stored = await world.Stored(Potion);

            Assert.Equal("guild_storage_transfer", await restore.Restore(world.Customer, "A", dump, "admin"));
            await world.Execute("DELETE FROM GuildStorageTransferReceipts WHERE CustomerGUID = @Customer AND CharacterID = @CharacterID", null, "A");
            Assert.Equal("guild_storage_transfer", await restore.Restore(world.Customer, "A", dump, "admin"));

            Assert.Equal(bag, await world.Bag("A"));
            Assert.Equal(stored, await world.Stored(Potion));
            Assert.Equal(deposit ? 4 : 10, await world.InBag("A", Potion));
        }

        /// <summary>A backup taken after the character's last transfer restores as before.</summary>
        [PostgresFact]
        public async Task RestoreFromABackupAfterTheLastTransfer_Succeeds()
        {
            const string dump = "openworldserver-20261130T130000Z.dump";
            var world = await World.Create(_databases);
            await world.PutInBag("A", Potion, 7, slot: 0);
            await world.Send("A", deposit: true, Potion, 3);
            CharacterRestoreRepository restore = await world.BackupToStaging(_databases, "A", dump);
            await world.PutInBag("A", "Item.Herb", 1, slot: 5);

            Assert.Null(await restore.Restore(world.Customer, "A", dump, "admin"));

            Assert.Equal(new[] { (0, Potion, 4) }, await world.Bag("A"));
            Assert.Equal(3, await world.Stored(Potion));
        }

        /// <summary>
        /// B's RegisterGuild stream is open through the real UsersRepository when B logs out. A's next transfer does not
        /// reach it: the stream ends with Unauthenticated instead of sending the storage.
        /// </summary>
        [PostgresFact]
        public async Task OpenStream_AfterItsSessionLoggedOut_GetsNoMoreStorage()
        {
            var world = await World.Create(_databases);
            await world.PutInBag("A", Potion, 7, slot: 0);
            using var cancel = new CancellationTokenSource();
            var stream = new RecordingStream();
            Task registration = world.Service().RegisterGuild(
                new GuildRegister { CustomerGuid = world.Customer.ToString(), UserId = "B", UserName = "B" },
                stream, world.Context("B", cancel.Token));
            Assert.Equal(GuildAction.MessageTypeInitial, Assert.Single(await stream.WaitFor(1)).GuildAction);

            await new UsersRepository(world.Options, NullLogger<UsersRepository>.Instance).Logout(world.Customer, world.SessionGuid("B"));
            await world.Send("A", deposit: true, Potion, 3);

            var ex = await Assert.ThrowsAsync<RpcException>(() => registration.WaitAsync(TimeSpan.FromSeconds(30)));
            Assert.Equal(StatusCode.Unauthenticated, ex.StatusCode);
            Assert.Single(await stream.WaitFor(0));
            Assert.Equal(3, await world.Stored(Potion));
        }

        [PostgresFact]
        public async Task DepositNeverTakesEquippedRows()
        {
            var world = await World.Create(_databases);
            await world.PutInBag("A", Sword, 1, slot: 1000);

            var ex = await Assert.ThrowsAsync<RpcException>(() => world.Send("A", deposit: true, Sword, 1));

            Assert.Equal(StatusCode.FailedPrecondition, ex.StatusCode);
            Assert.Equal(new[] { (1000, Sword, 1) }, await world.Bag("A"));
            Assert.Equal(0, await world.Stored(Sword));
        }

        /// <summary>
        /// Two swords with their own identities go through storage and come out as two one-sword slots with the same
        /// identities: never one slot holding both, never an identity dropped or held twice.
        /// </summary>
        [PostgresFact]
        public async Task DistinctInstances_RoundTripWithTheirIdentities_EachInItsOwnSlot()
        {
            var world = await World.Create(_databases);
            Guid first = Guid.NewGuid(), second = Guid.NewGuid();
            await world.PutInBag("A", Sword, 1, slot: 0, instanceId: first);
            await world.PutInBag("A", Sword, 1, slot: 3, instanceId: second);

            await world.Send("A", deposit: true, Sword, 2);
            Assert.Empty(await world.Bag("A"));
            Assert.Equal(new Guid?[] { first, second }.OrderBy(g => g), (await world.StoredInstances(Sword)).OrderBy(g => g));

            await world.Send("B", deposit: false, Sword, 2);

            var bag = await world.BagWithInstances("B");
            Assert.Equal(new[] { 0, 1 }, bag.Select(s => s.Slot));
            Assert.All(bag, s => Assert.Equal(1, s.Quantity));
            Assert.Equal(new Guid?[] { first, second }.OrderBy(g => g), bag.Select(s => s.InstanceId).OrderBy(g => g));
            Assert.Equal(0, await world.Stored(Sword));
            Assert.Equal(1, await world.CopiesOf(first));
            Assert.Equal(1, await world.CopiesOf(second));
        }

        /// <summary>Part of an identified stack leaves the identity with the bag row; the part split off carries none.</summary>
        [PostgresFact]
        public async Task PartOfAnIdentifiedStack_LeavesItsIdentityInTheBag()
        {
            var world = await World.Create(_databases);
            Guid stackId = Guid.NewGuid();
            await world.PutInBag("A", Potion, 5, slot: 0, instanceId: stackId);

            await world.Send("A", deposit: true, Potion, 2);
            await world.Send("B", deposit: false, Potion, 2);

            Assert.Equal(new[] { (0, 3, (Guid?)stackId) }, (await world.BagWithInstances("A")).Select(s => (s.Slot, s.Quantity, s.InstanceId)));
            Assert.Equal(new[] { (0, 2, (Guid?)null) }, (await world.BagWithInstances("B")).Select(s => (s.Slot, s.Quantity, s.InstanceId)));
            Assert.Equal(1, await world.CopiesOf(stackId));
        }

        /// <summary>
        /// A withdrawal never builds a bag slot larger than a bag stack the game made: storage packs to the largest
        /// SourceStackQuantity it holds for the item, and never past 65535 (the game loads a slot's quantity as uint16).
        /// </summary>
        [PostgresFact]
        public async Task Withdrawal_IsPackedIntoStacksNoLargerThanTheGameMade()
        {
            var world = await World.Create(_databases);

            // Potions taken one at a time from a stack of 20: one slot of 3 comes back, not three slots of 1.
            await world.PutInBag("A", Potion, 20, slot: 0);
            for (int i = 0; i < 3; i++)
            {
                await world.Send("A", deposit: true, Potion, 1);
            }
            await world.Send("B", deposit: false, Potion, 3);
            Assert.Equal(new[] { (0, Potion, 3) }, await world.Bag("B"));

            // Unidentified items that only ever sat one to a slot come back one to a slot.
            for (int i = 0; i < 3; i++)
            {
                await world.Store(Sword, 1);
            }
            await world.Send("B", deposit: false, Sword, 3);
            Assert.Equal(new[] { (0, Potion, 3), (1, Sword, 1), (2, Sword, 1), (3, Sword, 1) }, await world.Bag("B"));

            // A balance beyond one uint16 stack is split at 65535.
            await world.Store("Item.Arrow", 40000, sourceStackQuantity: 65535);
            await world.Store("Item.Arrow", 40000, sourceStackQuantity: 65535);
            await world.Send("A", deposit: false, "Item.Arrow", 80000);
            Assert.Equal(new[] { (0, Potion, 17), (1, "Item.Arrow", 65535), (2, "Item.Arrow", 14465) }, await world.Bag("A"));
        }

        /// <summary>
        /// RegisterGuild on the migrated schema, through the real repositories. The legacy settings read calls routines
        /// Postgres does not define and fails; the member still receives its guild, members and the storage an earlier
        /// transfer left, and no error text.
        /// </summary>
        [PostgresFact]
        public async Task RegisterGuild_DeliversThePersistedStorageToARealMember()
        {
            var world = await World.Create(_databases);
            await world.PutInBag("A", Potion, 7, slot: 0);
            await world.Send("A", deposit: true, Potion, 5);

            GuildToSend initial = await world.RegisterAndReadFirst("B");
            GuildToSend outsider = await world.RegisterAndReadFirst("O");

            Assert.Equal(GuildAction.MessageTypeInitial, initial.GuildAction);
            Assert.Equal(world.G.ToString("N"), initial.GuildInfo.GuildGuid);
            Assert.Equal(new[] { "A", "B" }, initial.GuildMembers.Select(m => m.CharName));
            GuildStorageItem stored = Assert.Single(initial.GuildBank.GuildCurrentStoredItems);
            Assert.Equal((Potion, 5), (stored.GuildItemId, stored.GuildItemQuantity));
            Assert.Equal(1, initial.GuildBank.GuildStorageVersion);
            Assert.Equal("", initial.GuildError);

            // O's own guild, which holds nothing; never G's storage.
            Assert.Equal(world.H.ToString("N"), outsider.GuildInfo.GuildGuid);
            Assert.Empty(outsider.GuildBank.GuildCurrentStoredItems);
        }

        /// <summary>
        /// A character as creation leaves it: the real CreateCharacterRequest and addsamsaracharacter, which seed a bag and
        /// set bIsNewCharacter. Its first login builds a new bag and saves it over that one unread, so until the flag is
        /// cleared a withdrawal would be lost and a deposit of the seeded items would mint them. Both are refused, then work.
        /// </summary>
        [PostgresFact]
        public async Task CreatedCharacter_CannotTransferBeforeItsFirstLogin_AndCanAfterIt()
        {
            const string arrows = "Item.Id.Equipment.Ammo.Arrow.Bronze";
            string connectionString = await _databases.CreateDatabaseAsync(SchemaSource.Migrated);
            await AddColumnsCreationWrites(connectionString);
            var world = await World.Create(connectionString);
            await world.CreateThroughPublicApi("Fresh", "Wanderer", accountOf: "A");
            await world.JoinG("Fresh");
            await world.SelectCharacter("Fresh");
            await world.Store(Potion, 10);
            Assert.Equal(50, await world.InBag("Fresh", arrows));

            var withdraw = await Assert.ThrowsAsync<RpcException>(() => world.Send("Fresh", deposit: false, Potion, 3));
            var deposit = await Assert.ThrowsAsync<RpcException>(() => world.Send("Fresh", deposit: true, arrows, 20));

            Assert.Equal(StatusCode.FailedPrecondition, withdraw.StatusCode);
            Assert.Equal(StatusCode.FailedPrecondition, deposit.StatusCode);
            Assert.Contains("Enter the world once", withdraw.Status.Detail);
            Assert.Contains("Enter the world once", deposit.Status.Detail);
            Assert.Equal((0, 50), (await world.InBag("Fresh", Potion), await world.InBag("Fresh", arrows)));
            Assert.Equal((10, 0), (await world.Stored(Potion), await world.Stored(arrows)));
            Assert.Null(await world.OwnerToken("Fresh"));

            // The first login: the zone server claims the character, clears the flag, saves the bag it built, and logs out.
            Guid token = await world.Claim("Fresh");
            Assert.Equal("", await world.CharactersRepository().AddOrUpdateOwnedCustomCharacterData(world.Customer,
                new AddOrUpdateCustomCharacterData
                {
                    CharacterName = "Fresh",
                    CustomFieldName = "CharacterPersistentData",
                    FieldValue = "{\"loginSlotIndex\":0,\"bIsNewCharacter\":false}"
                }, token) ?? "");
            var built = new List<UpdateCharacterInventory> { new UpdateCharacterInventory { ItemIDTag = arrows, Quantity = 30, InSlotNumber = 0, CustomData = "" } };
            UpdateCharacterInventoryResponse save = await world.InventorySave("Fresh", built, await world.Revision("Fresh"),
                new EconomyOptions(), token).Handle();
            Assert.True(save.Success, save.ErrorMessage);
            await world.EndSession("Fresh", token);

            await world.Send("Fresh", deposit: false, Potion, 3);
            await world.Send("Fresh", deposit: true, arrows, 20);

            Assert.Equal((3, 10), (await world.InBag("Fresh", Potion), await world.InBag("Fresh", arrows)));
            Assert.Equal((7, 20), (await world.Stored(Potion), await world.Stored(arrows)));
        }

        /// <summary>
        /// The flag is read as the zone server reads it: the key in any case, and data that is missing the flag or cannot
        /// be read is a character whose stored bag loads, so it keeps its storage.
        /// </summary>
        [PostgresTheory]
        [InlineData("{\"bIsNewCharacter\":true}", true)]
        [InlineData("{\"classTag\":\"x\",\"BIsNewCharacter\":true}", true)]
        [InlineData("{\"bIsNewCharacter\":false}", false)]
        [InlineData("{\"classTag\":\"x\"}", false)]
        [InlineData("[true]", false)]
        [InlineData("not json", false)]
        public async Task Withdraw_IsRefusedOnlyWhileTheStoredDataMarksANewCharacter(string persistentData, bool refused)
        {
            var world = await World.Create(_databases);
            await world.Store(Potion, 10);
            await world.Execute(@"INSERT INTO CustomCharacterData (CustomerGUID, CharacterID, CustomFieldName, FieldValue)
                VALUES (@Customer, @CharacterID, 'CharacterPersistentData', @Data)", new { Data = persistentData }, "A");

            Exception error = await Record.ExceptionAsync(() => world.Send("A", deposit: false, Potion, 3));

            Assert.Equal(refused ? StatusCode.FailedPrecondition : null, (error as RpcException)?.StatusCode);
            Assert.Equal(refused, error != null);
            Assert.Equal(refused ? (0, 10) : (3, 7), (await world.InBag("A", Potion), await world.Stored(Potion)));
        }

        /// <summary>
        /// B's registration waits on the guild row behind A's deposit, and B is removed from the guild meanwhile. Neither
        /// the snapshot nor the stream may then show B the storage A's deposit left.
        /// </summary>
        [PostgresFact]
        public async Task RegisterGuild_RacingTheMembersRemoval_DeliversNoStorage()
        {
            var world = await World.Create(_databases);
            await world.PutInBag("A", Potion, 7, slot: 0);
            using var cancel = new CancellationTokenSource();
            var stream = new RecordingStream();
            Task deposit = null;
            Task<GuildStorageSnapshot> snapshot = null;
            Task registration = null;

            await world.WhileGuildIsLocked(async waiting =>
            {
                deposit = world.Send("A", deposit: true, Potion, 5);
                await waiting(1);
                snapshot = world.Repository.GetSnapshotForCharacter(world.Caller("B"));
                registration = world.Service().RegisterGuild(
                    new GuildRegister { CustomerGuid = world.Customer.ToString(), UserId = "B", UserName = "B" },
                    stream, world.Context("B", cancel.Token));
                await waiting(3);
                await world.LeaveGuild("B");
            });
            await deposit;

            Assert.Null(await snapshot);

            // Another message to B's stream: it is still open, and nothing it was sent carries storage.
            var ask = new GuildToSend { CustomerGuid = world.Customer.ToString(), GuildAction = GuildAction.MessageTypeAsk };
            ask.GuildMembers.Add(new GuildMemberInfo { CharName = "A" });
            ask.GuildMembers.Add(new GuildMemberInfo { CharName = "B" });
            await world.Service().SendGuildMsg(ask, world.Context("A"));
            List<GuildToSend> written = await stream.WaitFor(1);
            Assert.False(registration.IsCompleted);
            cancel.Cancel();
            await registration.WaitAsync(TimeSpan.FromSeconds(30));

            Assert.Equal(GuildAction.MessageTypeAsk, Assert.Single(written).GuildAction);
            Assert.Equal(5, await world.Stored(Potion));
        }

        /// <summary>
        /// addsamsaracharacter uses every column of setup.sql's Characters, Class and CharInventory, and the migrations rebuild
        /// those tables with fewer. Adds what is missing, so the function that creates characters can run.
        /// </summary>
        private async Task AddColumnsCreationWrites(string connectionString)
        {
            const string columns = @"SELECT table_name || ' ADD COLUMN IF NOT EXISTS ' || column_name || ' ' || data_type
                    || CASE WHEN numeric_precision IS NULL THEN '' ELSE ' DEFAULT 0' END
                FROM information_schema.columns WHERE table_schema = 'public' AND table_name IN ('characters', 'class', 'charinventory')
                  AND is_identity = 'NO' AND COALESCE(column_default, '') NOT LIKE 'nextval%'";
            await using var setup = new NpgsqlConnection(_databases.ConnectionString(SchemaSource.SetupSql));
            await using var migrated = new NpgsqlConnection(connectionString);
            foreach (string column in await setup.QueryAsync<string>(columns))
            {
                await migrated.ExecuteAsync("ALTER TABLE " + column);
            }
        }

        /// <summary>One customer's accounts, characters, guilds and bags in the shared migrated database.</summary>
        private sealed class World
        {
            private readonly string _connectionString;
            private readonly Dictionary<string, (int CharacterID, Guid UserGUID, Guid SessionGUID, int CharInventoryID)> _characters = new();
            private int _classId;

            private World(string connectionString)
            {
                _connectionString = connectionString;
                Options = Microsoft.Extensions.Options.Options.Create(new StorageOptions { OWSDBBackend = "postgres", OWSDBConnectionString = connectionString });
                Repository = new GuildStorageRepository(Options);
            }

            public Guid Customer { get; } = Guid.NewGuid();
            public Guid G { get; } = Guid.NewGuid();
            public Guid H { get; } = Guid.NewGuid();
            public int GuildIdG { get; private set; }
            public Microsoft.Extensions.Options.IOptions<StorageOptions> Options { get; }
            public GuildStorageRepository Repository { get; }

            public static Task<World> Create(PostgresTestDatabases databases) => Create(databases.ConnectionString(SchemaSource.Migrated));

            public static async Task<World> Create(string connectionString)
            {
                var world = new World(connectionString);
                await using var connection = new NpgsqlConnection(world._connectionString);
                var args = new { world.Customer, world.G, world.H, Suffix = world.Customer.ToString("N") };

                world._classId = await connection.QuerySingleAsync<int>(@"
                    INSERT INTO Class (CustomerGUID, ClassName, StartingMapName, X, Y, Z)
                    VALUES (@Customer, 'GuildStorageClass', 'TestMap', 0, 0, 0) RETURNING ClassID", args);
                foreach (string name in new[] { "A", "B", "O", "N" })
                {
                    await world.AddCharacter(name);
                }

                world.GuildIdG = await connection.QuerySingleAsync<int>(@"
                    INSERT INTO Guild (CustomerGUID, GuildGuid, GuildName, GuildDate)
                    VALUES (@Customer, @G, 'G-' || @Suffix, NOW()) RETURNING GuildID", args);
                int guildIdH = await connection.QuerySingleAsync<int>(@"
                    INSERT INTO Guild (CustomerGUID, GuildGuid, GuildName, GuildDate)
                    VALUES (@Customer, @H, 'H-' || @Suffix, NOW()) RETURNING GuildID", args);
                await connection.ExecuteAsync(@"
                    INSERT INTO GuildMember (CustomerGUID, GuildID, CharacterID, GuildRank, GuildJoinedDate)
                    SELECT CustomerGUID, CASE WHEN CharName = 'O' THEN @H ELSE @G END, CharacterID, 1, NOW()
                    FROM Characters WHERE CustomerGUID = @Customer AND CharName IN ('A', 'B', 'O')",
                    new { world.Customer, G = world.GuildIdG, H = guildIdH });

                return world;
            }

            /// <summary>
            /// A character on an account of its own, with a bag and a live session that selected it. The bag row carries
            /// the legacy InventorySize 16 that character creation still writes; the bag itself has BagLayout.BagSlots.
            /// </summary>
            /// <param name="accountOf">Put it on this character's account instead, sharing that account's session.</param>
            public async Task AddCharacter(string name, string accountOf = null)
            {
                await using var connection = new NpgsqlConnection(_connectionString);
                Guid userGUID = accountOf == null ? Guid.NewGuid() : _characters[accountOf].UserGUID;
                if (accountOf == null)
                {
                    await connection.ExecuteAsync(@"INSERT INTO Users
                        (UserGUID, CustomerGUID, FirstName, LastName, Email, PasswordHash, Role)
                        VALUES (@UserGUID, @Customer, 'Test', 'Owner', @Email, 'x', 'Player')",
                        new { UserGUID = userGUID, Customer, Email = $"{userGUID:N}@example.com" });
                }
                int characterID = await connection.QuerySingleAsync<int>(@"
                    INSERT INTO Characters (CustomerGUID, UserGUID, CharName, ClassID, X, Y, Z)
                    VALUES (@Customer, @UserGUID, @Name, @ClassID, 0, 0, 0) RETURNING CharacterID",
                    new { Customer, UserGUID = userGUID, Name = name, ClassID = _classId });
                int inventoryID = await connection.QuerySingleAsync<int>(@"
                    INSERT INTO CharInventory (CustomerGUID, CharacterID, InventoryName, InventorySize)
                    VALUES (@Customer, @CharacterID, 'Bag', 16) RETURNING CharInventoryID",
                    new { Customer, CharacterID = characterID });
                Guid sessionGUID = accountOf != null ? _characters[accountOf].SessionGUID : await connection.QuerySingleAsync<Guid>(@"
                    INSERT INTO UserSessions (CustomerGUID, UserGUID, LoginDate, SelectedCharacterName)
                    VALUES (@Customer, @UserGUID, LOCALTIMESTAMP, @Name) RETURNING UserSessionGUID",
                    new { Customer, UserGUID = userGUID, Name = name });
                _characters[name] = (characterID, userGUID, sessionGUID, inventoryID);
            }

            /// <summary>A new character of <paramref name="className"/>, made by PublicAPI's CreateCharacter on that account's session.</summary>
            public async Task CreateThroughPublicApi(string name, string className, string accountOf)
            {
                await using var connection = new NpgsqlConnection(_connectionString);
                await connection.ExecuteAsync(@"INSERT INTO Class (CustomerGUID, ClassName, StartingMapName, X, Y, Z)
                    VALUES (@Customer, @ClassName, 'TestMap', 0, 0, 0)", new { Customer, ClassName = className });
                var request = new CreateCharacterRequest
                {
                    UserSessionGUID = _characters[accountOf].SessionGUID,
                    CharacterName = name,
                    ClassName = className,
                    InitialPersistentData = "{\"loginSlotIndex\":0,\"bIsNewCharacter\":false}"
                };
                request.SetData(new UsersRepository(Options, NullLogger<UsersRepository>.Instance), new DefaultPublicAPIInputValidation(),
                    new HeaderCustomerGUID { CustomerGUID = Customer });
                var created = Assert.IsType<CreateCharacter>(Assert.IsType<OkObjectResult>(await request.Handle()).Value);
                Assert.True(created.Success, created.ErrorMessage);
                (int characterID, int inventoryID) = await connection.QuerySingleAsync<(int, int)>(@"
                    SELECT C.CharacterID, I.CharInventoryID FROM Characters C
                    INNER JOIN CharInventory I ON I.CustomerGUID = C.CustomerGUID AND I.CharacterID = C.CharacterID
                    WHERE C.CustomerGUID = @Customer AND C.CharName = @Name", new { Customer, Name = name });
                _characters[name] = (characterID, _characters[accountOf].UserGUID, _characters[accountOf].SessionGUID, inventoryID);
            }

            /// <summary>The player selects this character on the account's existing session.</summary>
            public async Task SelectCharacter(string character)
            {
                SuccessAndErrorMessage selected = await new UsersRepository(Options, NullLogger<UsersRepository>.Instance)
                    .UserSessionSetSelectedCharacter(Customer, _characters[character].SessionGUID, character);
                Assert.True(selected.Success, selected.ErrorMessage);
            }

            public Task JoinG(string character) => Execute(@"
                INSERT INTO GuildMember (CustomerGUID, GuildID, CharacterID, GuildRank, GuildJoinedDate)
                VALUES (@Customer, @GuildID, @CharacterID, 1, NOW())", new { GuildID = GuildIdG }, character);

            public Task LeaveGuild(string character) => Execute(
                "DELETE FROM GuildMember WHERE CustomerGUID = @Customer AND CharacterID = @CharacterID", null, character);

            /// <summary>Removes the character and the rows of it these tests create.</summary>
            public Task DeleteCharacter(string character) => Execute(@"
                DELETE FROM CharInventoryItems WHERE CharInventoryID IN
                    (SELECT CharInventoryID FROM CharInventory WHERE CustomerGUID = @Customer AND CharacterID = @CharacterID);
                DELETE FROM CharInventory WHERE CustomerGUID = @Customer AND CharacterID = @CharacterID;
                DELETE FROM GuildMember WHERE CustomerGUID = @Customer AND CharacterID = @CharacterID;
                DELETE FROM CharacterOwners WHERE CustomerGUID = @Customer AND CharacterID = @CharacterID;
                DELETE FROM Characters WHERE CustomerGUID = @Customer AND CharacterID = @CharacterID;", null, character);

            /// <summary>
            /// Runs <paramref name="body"/> while another transaction holds G's row. The function it is given waits until
            /// that many backends are blocked, directly or behind one another, by that transaction.
            /// </summary>
            public async Task WhileGuildIsLocked(Func<Func<int, Task>, Task> body)
            {
                await using var connection = new NpgsqlConnection(_connectionString);
                await connection.OpenAsync();
                await using NpgsqlTransaction tx = await connection.BeginTransactionAsync();
                await connection.ExecuteAsync("SELECT 1 FROM Guild WHERE CustomerGUID = @Customer AND GuildID = @GuildID FOR UPDATE",
                    new { Customer, GuildID = GuildIdG }, tx);
                int pid = connection.ProcessID;
                await body(async count =>
                {
                    await using var watcher = new NpgsqlConnection(_connectionString);
                    var deadline = DateTime.UtcNow.AddSeconds(30);
                    while (await watcher.ExecuteScalarAsync<int>(@"
                        WITH RECURSIVE blocked(pid) AS (
                            SELECT pid FROM pg_stat_activity WHERE @Pid = ANY(pg_blocking_pids(pid))
                            UNION
                            SELECT a.pid FROM pg_stat_activity a INNER JOIN blocked b ON b.pid = ANY(pg_blocking_pids(a.pid)))
                        SELECT COUNT(*)::INT FROM blocked", new { Pid = pid }) < count)
                    {
                        Assert.True(DateTime.UtcNow < deadline, "The transfers never waited on the guild row.");
                        await Task.Delay(20);
                    }
                });
                await tx.CommitAsync();
            }

            public int Id(string character) => _characters[character].CharacterID;

            public GuildStorageCaller Caller(string character) => new GuildStorageCaller
            {
                CustomerGUID = Customer,
                UserGUID = _characters[character].UserGUID,
                CharacterID = _characters[character].CharacterID
            };

            public CallContext Context(string character, CancellationToken cancellationToken = default) =>
                new CallContext(Customer, _characters[character].SessionGUID, cancellationToken);

            /// <summary>GuildService as OWSGuild builds it on Postgres: sessions resolved by the real GetUserSession.</summary>
            public GuildService Service() =>
                CreateService(Repository, new UsersRepository(Options, NullLogger<UsersRepository>.Instance),
                    characters: CharactersRepository());

            public Task Send(string sessionCharacter, bool deposit, string itemId, int quantity, string[] claimedMembers = null) =>
                Service().SendGuildMsg(
                    StorageMessage(Customer, G, deposit, itemId, quantity, claimedMembers ?? Array.Empty<string>()),
                    Context(sessionCharacter));

            /// <summary>Opens a RegisterGuild stream as <paramref name="character"/>, reads its first message, and closes it.</summary>
            public async Task<GuildToSend> RegisterAndReadFirst(string character)
            {
                using var cancel = new CancellationTokenSource();
                var stream = new RecordingStream();
                Task registration = Service().RegisterGuild(
                    new GuildRegister { CustomerGuid = Customer.ToString(), UserId = character, UserName = character },
                    stream, Context(character, cancel.Token));
                List<GuildToSend> written = await stream.WaitFor(1);
                cancel.Cancel();
                await registration.WaitAsync(TimeSpan.FromSeconds(30));
                return Assert.Single(written);
            }

            public async Task Store(string itemId, int quantity, int? sourceStackQuantity = null, Guid? instanceId = null)
            {
                await using var connection = new NpgsqlConnection(_connectionString);
                await connection.ExecuteAsync(@"
                    INSERT INTO GuildStorage (CustomerGUID, GuildID, ItemIDTag, Quantity, CustomData, InstanceId, SourceStackQuantity)
                    VALUES (@Customer, @GuildID, @ItemIDTag, @Quantity, '', @InstanceId, @SourceStackQuantity)",
                    new { Customer, GuildID = GuildIdG, ItemIDTag = itemId, Quantity = quantity, InstanceId = instanceId,
                        SourceStackQuantity = sourceStackQuantity ?? quantity });
            }

            public async Task PutInBag(string character, string itemId, int quantity, int slot, Guid? instanceId = null, string customData = "")
            {
                await using var connection = new NpgsqlConnection(_connectionString);
                await connection.ExecuteAsync(@"
                    INSERT INTO CharInventoryItems (CustomerGUID, CharInventoryID, ItemIDTag, Quantity, InSlotNumber, CustomData, InstanceId)
                    VALUES (@Customer, @CharInventoryID, @ItemIDTag, @Quantity, @Slot, @CustomData, @InstanceId)",
                    new { Customer, CharInventoryID = _characters[character].CharInventoryID, ItemIDTag = itemId, Quantity = quantity,
                        Slot = slot, CustomData = customData, InstanceId = instanceId });
            }

            public async Task<int> Stored(string itemId)
            {
                await using var connection = new NpgsqlConnection(_connectionString);
                return await connection.ExecuteScalarAsync<int>(@"
                    SELECT COALESCE(SUM(Quantity), 0)::INT FROM GuildStorage
                    WHERE CustomerGUID = @Customer AND GuildID = @GuildID AND ItemIDTag = @ItemIDTag",
                    new { Customer, GuildID = GuildIdG, ItemIDTag = itemId });
            }

            public async Task<List<Guid?>> StoredInstances(string itemId)
            {
                await using var connection = new NpgsqlConnection(_connectionString);
                return (await connection.QueryAsync<Guid?>(@"
                    SELECT InstanceId FROM GuildStorage
                    WHERE CustomerGUID = @Customer AND GuildID = @GuildID AND ItemIDTag = @ItemIDTag",
                    new { Customer, GuildID = GuildIdG, ItemIDTag = itemId })).ToList();
            }

            /// <summary>How many rows, in any bag or guild storage of this customer, carry this identity.</summary>
            public async Task<int> CopiesOf(Guid instanceId)
            {
                await using var connection = new NpgsqlConnection(_connectionString);
                return await connection.ExecuteScalarAsync<int>(@"
                    SELECT (SELECT COUNT(*) FROM CharInventoryItems WHERE CustomerGUID = @Customer AND InstanceId = @InstanceId)
                         + (SELECT COUNT(*) FROM GuildStorage WHERE CustomerGUID = @Customer AND InstanceId = @InstanceId)",
                    new { Customer, InstanceId = instanceId });
            }

            public async Task<int> InBag(string character, string itemId) =>
                (await Bag(character)).Where(s => s.Item2 == itemId).Sum(s => s.Item3);

            public async Task<(int, string, int)[]> Bag(string character)
            {
                await using var connection = new NpgsqlConnection(_connectionString);
                return (await connection.QueryAsync<(int, string, int)>(@"
                    SELECT InSlotNumber, ItemIDTag, Quantity FROM CharInventoryItems
                    WHERE CustomerGUID = @Customer AND CharInventoryID = @CharInventoryID ORDER BY InSlotNumber",
                    new { Customer, CharInventoryID = _characters[character].CharInventoryID })).ToArray();
            }

            public async Task<List<(int Slot, int Quantity, Guid? InstanceId)>> BagWithInstances(string character)
            {
                await using var connection = new NpgsqlConnection(_connectionString);
                return (await connection.QueryAsync<(int Slot, int Quantity, Guid? InstanceId)>(@"
                    SELECT InSlotNumber, Quantity, InstanceId FROM CharInventoryItems
                    WHERE CustomerGUID = @Customer AND CharInventoryID = @CharInventoryID ORDER BY InSlotNumber",
                    new { Customer, CharInventoryID = _characters[character].CharInventoryID })).ToList();
            }

            /// <summary>The bag as the zone server would save it.</summary>
            public async Task<List<UpdateCharacterInventory>> Snapshot(string character) =>
                (await Bag(character))
                    .Select(s => new UpdateCharacterInventory { InSlotNumber = s.Item1, ItemIDTag = s.Item2, Quantity = s.Item3, CustomData = "" })
                    .ToList();

            /// <summary>Puts one herb in every bag slot (0 to BagLayout.BagSlots - 1) except <paramref name="freeSlots"/>.</summary>
            public async Task FillBag(string character, params int[] freeSlots)
            {
                await using var connection = new NpgsqlConnection(_connectionString);
                await connection.ExecuteAsync(@"
                    INSERT INTO CharInventoryItems (CustomerGUID, CharInventoryID, ItemIDTag, Quantity, InSlotNumber, CustomData)
                    SELECT @Customer, @CharInventoryID, 'Item.Herb', 1, s, ''
                    FROM generate_series(0, @BagSlots - 1) AS s
                    WHERE s <> ALL(@FreeSlots)",
                    new { Customer, CharInventoryID = _characters[character].CharInventoryID, BagLayout.BagSlots, FreeSlots = freeSlots });
            }

            public string ConnectionString => _connectionString;

            public Guid SessionGuid(string character) => _characters[character].SessionGUID;

            public async Task<DateTime?> LastConfirmed(string character)
            {
                await using var connection = new NpgsqlConnection(_connectionString);
                return await connection.ExecuteScalarAsync<DateTime?>(
                    "SELECT LastConfirmedAt FROM CharacterOwners WHERE CustomerGUID = @Customer AND CharacterID = @CharacterID",
                    new { Customer, CharacterID = _characters[character].CharacterID });
            }

            /// <summary>
            /// Waits until a backend is waiting on a lock <paramref name="blockerPid"/> holds, and returns its pid. Fails if
            /// <paramref name="waiting"/> finishes first: it was never held up by that lock.
            /// </summary>
            public async Task<int> BlockedBy(int blockerPid, Task waiting)
            {
                await using var connection = new NpgsqlConnection(_connectionString);
                var deadline = DateTime.UtcNow.AddSeconds(30);
                while (DateTime.UtcNow < deadline)
                {
                    Assert.False(waiting.IsCompleted, $"Finished without waiting on a lock held by backend {blockerPid}.");
                    int? pid = await connection.ExecuteScalarAsync<int?>(
                        "SELECT pid FROM pg_stat_activity WHERE @Blocker = ANY(pg_blocking_pids(pid)) LIMIT 1",
                        new { Blocker = blockerPid });
                    if (pid.HasValue)
                    {
                        return pid.Value;
                    }
                    await Task.Delay(20);
                }
                throw new TimeoutException($"Nothing waited on a lock held by backend {blockerPid}.");
            }

            /// <summary>
            /// Loads <paramref name="character"/> as it is now (account, class, character with its transfer count, bag)
            /// into a new staging database, as a backup taken at this moment, and returns a restore from it.
            /// </summary>
            public async Task<CharacterRestoreRepository> BackupToStaging(PostgresTestDatabases databases, string character, string dump)
            {
                var c = _characters[character];
                string stagingConnectionString = await databases.CreateDatabaseAsync(SchemaSource.Migrated);
                await using var live = new NpgsqlConnection(_connectionString);
                long transfers = await live.ExecuteScalarAsync<long>(
                    "SELECT GuildStorageTransferSeq FROM Characters WHERE CustomerGUID = @Customer AND CharacterID = @CharacterID",
                    new { Customer, c.CharacterID });
                var bag = await BagWithInstances(character);
                var items = (await Bag(character)).Zip(bag, (b, i) => new { Slot = b.Item1, Item = b.Item2, Quantity = b.Item3, i.InstanceId });

                await using var staging = new NpgsqlConnection(stagingConnectionString);
                await staging.ExecuteAsync(@"INSERT INTO Users (UserGUID, CustomerGUID, FirstName, LastName, Email, PasswordHash, Role)
                    VALUES (@UserGUID, @Customer, 'Test', 'Owner', @Email, 'x', 'Player')",
                    new { c.UserGUID, Customer, Email = $"{c.UserGUID:N}@example.com" });
                await staging.ExecuteAsync(@"INSERT INTO Class (ClassID, CustomerGUID, ClassName, StartingMapName, X, Y, Z)
                    VALUES (@ClassID, @Customer, 'GuildStorageClass', 'TestMap', 0, 0, 0)", new { ClassID = _classId, Customer });
                await staging.ExecuteAsync(@"INSERT INTO Characters (CustomerGUID, CharacterID, UserGUID, CharName, X, Y, Z, ClassID, Gold, GuildStorageTransferSeq)
                    VALUES (@Customer, @CharacterID, @UserGUID, @Name, 0, 0, 0, @ClassID, 0, @Transfers)",
                    new { Customer, c.CharacterID, c.UserGUID, Name = character, ClassID = _classId, Transfers = transfers });
                int inventoryID = await staging.ExecuteScalarAsync<int>(@"INSERT INTO CharInventory (CustomerGUID, CharacterID, InventoryName, InventorySize)
                    VALUES (@Customer, @CharacterID, 'Bag', 16) RETURNING CharInventoryID", new { Customer, c.CharacterID });
                foreach (var item in items)
                {
                    await staging.ExecuteAsync(@"INSERT INTO CharInventoryItems (CustomerGUID, CharInventoryID, ItemIDTag, Quantity, InSlotNumber, CustomData, InstanceId)
                        VALUES (@Customer, @CharInventoryID, @Item, @Quantity, @Slot, '', @InstanceId)",
                        new { Customer, CharInventoryID = inventoryID, item.Item, item.Quantity, item.Slot, item.InstanceId });
                }
                await staging.ExecuteAsync("CREATE TABLE staging_meta (dump TEXT NOT NULL); INSERT INTO staging_meta VALUES (@Dump)", new { Dump = dump });
                return new CharacterRestoreRepository(_connectionString, stagingConnectionString);
            }

            public CharactersRepository CharactersRepository() => new CharactersRepository(Options, NullLogger<CharactersRepository>.Instance);

            /// <summary>A zone server's api/Characters/ClaimCharacter for this character; returns its owner token.</summary>
            public async Task<Guid> Claim(string character)
            {
                ClaimCharacterResult claim = await new CharacterOwnersRepository(Options).ClaimByName(Customer, character, 1);
                Assert.True(claim.Success, claim.ErrorMessage);
                Assert.Equal(0, claim.HandoverSeconds);
                return claim.OwnerToken;
            }

            /// <summary>The owner's PlayerLogout: no longer live, but its token still writes (late saves land).</summary>
            public Task EndSession(string character, Guid ownerToken) =>
                new CharacterOwnersRepository(Options).EndOwnerSession(Customer, character, ownerToken);

            public async Task<Guid?> OwnerToken(string character)
            {
                await using var connection = new NpgsqlConnection(_connectionString);
                return await connection.ExecuteScalarAsync<Guid?>(
                    "SELECT OwnerToken FROM CharacterOwners WHERE CustomerGUID = @Customer AND CharacterID = @CharacterID",
                    new { Customer, CharacterID = _characters[character].CharacterID });
            }

            /// <summary>Runs <paramref name="sql"/> with @Customer and @CharacterID (of <paramref name="character"/>) bound.</summary>
            public async Task Execute(string sql, object args, string character)
            {
                var parameters = new DynamicParameters(args);
                parameters.Add("Customer", Customer);
                parameters.Add("CharacterID", _characters[character].CharacterID);
                await using var connection = new NpgsqlConnection(_connectionString);
                await connection.ExecuteAsync(sql, parameters);
            }

            public async Task<long> StorageVersion()
            {
                await using var connection = new NpgsqlConnection(_connectionString);
                return await connection.ExecuteScalarAsync<long>(
                    "SELECT StorageVersion FROM Guild WHERE CustomerGUID = @Customer AND GuildID = @GuildID",
                    new { Customer, GuildID = GuildIdG });
            }

            /// <summary>The zone server's api/Characters/UpdateCharacterInventory save.</summary>
            public UpdateCharacterInventoryRequest InventorySave(string character, List<UpdateCharacterInventory> bag, long? expectedRevision,
                EconomyOptions economy, Guid? ownerToken = null)
            {
                var request = new UpdateCharacterInventoryRequest
                {
                    CharacterName = character,
                    Inventory = bag,
                    ExpectedRevision = expectedRevision,
                    OwnerToken = ownerToken
                };
                request.SetData(CharactersRepository(), new HeaderCustomerGUID { CustomerGUID = Customer }, economy);
                return request;
            }

            /// <summary>The zone server's periodic api/Characters/UpdateCharacterData autosave.</summary>
            public UpdateCharacterDataRequest DataSave(string character, List<UpdateCharacterInventory> bag, long? expectedRevision,
                EconomyOptions economy, Guid? ownerToken = null)
            {
                var request = new UpdateCharacterDataRequest
                {
                    CharacterName = character,
                    CharQuests = new List<UpdateCharacterQuest>(),
                    CharInventory = bag,
                    CharStats = new List<UpdateCharacterStats>(),
                    ExpectedRevision = expectedRevision,
                    OwnerToken = ownerToken
                };
                request.SetData(CharactersRepository(), new HeaderCustomerGUID { CustomerGUID = Customer }, economy);
                return request;
            }

            /// <summary>A numbered combined save (bag, quests and stats) at the current revision.</summary>
            public async Task<UpdateCharacterDataResponse> CombinedSave(string character, List<UpdateCharacterInventory> bag, Guid ownerToken, long saveSeq) =>
                await CharactersRepository().UpdateCharacterData(Customer, character, new List<UpdateCharacterQuest>(), bag,
                    new List<UpdateCharacterStats>(), ownerToken, expectedRevision: await Revision(character), saveSeq: saveSeq);

            public async Task<long> Revision(string character)
            {
                await using var connection = new NpgsqlConnection(_connectionString);
                return await connection.ExecuteScalarAsync<long>(
                    "SELECT EconomyRevision FROM Characters WHERE CustomerGUID = @Customer AND CharacterID = @CharacterID",
                    new { Customer, CharacterID = _characters[character].CharacterID });
            }
        }
    }
}
