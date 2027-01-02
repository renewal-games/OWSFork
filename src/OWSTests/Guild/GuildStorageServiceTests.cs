using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Grpc.Core;
using GuildServiceApp.Protos;
using OWSData.Models.Composites;
using OWSData.Models.StoredProcs;
using OWSData.Repositories.Interfaces;
using OWSGuild.Service;
using OWSShared.Grpc;
using Xunit;
using static OWSTests.Guild.GuildStorageTestDoubles;

namespace OWSTests.Guild
{
    /// <summary>
    /// Code issue #188: SendGuildMsg's storage actions trusted the caller's guild, quantities and recipient list.
    /// These cover the service's side with a fake repository; GuildStorageTransferTests run the same paths on Postgres.
    /// </summary>
    [Collection(OWSTests.Grpc.SessionAuthEnvironmentCollection.Name)]
    public class GuildStorageServiceTests : IDisposable
    {
        private static readonly Guid Customer = Guid.Parse("44444444-4444-4444-4444-444444444444");
        private static readonly Guid GuildGuid = Guid.Parse("55555555-5555-5555-5555-555555555555");
        private const int A = 101;
        private const int B = 102;
        private const int Outsider = 103;

        private readonly string _previous = Environment.GetEnvironmentVariable(GrpcSessionAuth.RequireSessionAuthVariable);

        public GuildStorageServiceTests() => Environment.SetEnvironmentVariable(GrpcSessionAuth.RequireSessionAuthVariable, "true");
        public void Dispose() => Environment.SetEnvironmentVariable(GrpcSessionAuth.RequireSessionAuthVariable, _previous);

        [Theory]
        [InlineData(true, -5)]
        [InlineData(true, 0)]
        [InlineData(false, -5)]
        [InlineData(false, 0)]
        public async Task NonPositiveQuantity_IsInvalidArgument_AndNeverReachesStorage(bool deposit, int quantity)
        {
            var storage = new FakeStorage();

            var ex = await Assert.ThrowsAsync<RpcException>(() => CreateService(storage, Session("A", A))
                .SendGuildMsg(StorageMessage(Customer, GuildGuid, deposit, "Item.Potion", quantity), new CallContext(Customer)));

            Assert.Equal(StatusCode.InvalidArgument, ex.StatusCode);
            Assert.Empty(storage.Calls);
        }

        /// <summary>A transfer without its own ID could not be told apart from a retry, so it is refused before storage.</summary>
        [Theory]
        [InlineData("")]
        [InlineData("not-a-uuid")]
        [InlineData("00000000-0000-0000-0000-000000000000")]
        public async Task MissingOrInvalidTransferId_IsInvalidArgument_AndNeverReachesStorage(string transferId)
        {
            var storage = new FakeStorage();
            GuildToSend message = StorageMessage(Customer, GuildGuid, true, "Item.Potion", 1);
            message.GuildBank.GuildStorageTransferId = transferId;

            var ex = await Assert.ThrowsAsync<RpcException>(() => CreateService(storage, Session("A", A))
                .SendGuildMsg(message, new CallContext(Customer)));

            Assert.Equal(StatusCode.InvalidArgument, ex.StatusCode);
            Assert.Contains("guild_storage_transfer_id", ex.Status.Detail);
            Assert.Empty(storage.Calls);
        }

        [Fact]
        public async Task TransferId_IsPassedToStorage()
        {
            var storage = new FakeStorage();
            GuildToSend message = StorageMessage(Customer, GuildGuid, true, "Item.Potion", 1);

            await CreateService(storage, Session("A", A)).SendGuildMsg(message, new CallContext(Customer));

            Assert.Equal(Guid.Parse(message.GuildBank.GuildStorageTransferId), Assert.Single(storage.Calls).TransferID);
        }

        /// <summary>A retry of a committed transfer succeeds and notifies nobody: the first attempt already did.</summary>
        [Fact]
        public async Task ReplayedTransfer_Succeeds_AndNotifiesNobody()
        {
            var storage = new FakeStorage { Fixed = new GuildStorageTransferResult { Success = true, Replayed = true }, Members = { (A, "A") } };
            using var a = Register(Customer, A);

            await CreateService(storage, Session("A", A))
                .SendGuildMsg(StorageMessage(Customer, GuildGuid, true, "Item.Potion", 1), new CallContext(Customer));

            Assert.Single(storage.Calls);
            Assert.Empty(await a.Delivered());
        }

        [Fact]
        public async Task WithSessionAuthOff_StorageIsRefused_BecauseNoCharacterIsVerified()
        {
            Environment.SetEnvironmentVariable(GrpcSessionAuth.RequireSessionAuthVariable, "false");
            var storage = new FakeStorage();

            var ex = await Assert.ThrowsAsync<RpcException>(() => CreateService(storage, (OWSData.Models.StoredProcs.GetUserSession)null)
                .SendGuildMsg(StorageMessage(Customer, GuildGuid, false, "Item.Potion", 1), new CallContext(Customer)));

            Assert.Equal(StatusCode.Unauthenticated, ex.StatusCode);
            Assert.Empty(storage.Calls);
        }

        /// <summary>
        /// GetUserSession resolves the selected character by exact name and the session's user. A session whose selected
        /// name matches none of its user's characters has no CharacterID, and storage never falls back to the name.
        /// </summary>
        [Fact]
        public async Task SessionWithoutAResolvedCharacter_IsRefused_AndNeverReachesStorage()
        {
            var storage = new FakeStorage();

            var ex = await Assert.ThrowsAsync<RpcException>(() => CreateService(storage, Session("A ", 0))
                .SendGuildMsg(StorageMessage(Customer, GuildGuid, true, "Item.Potion", 1), new CallContext(Customer)));

            Assert.Equal(StatusCode.Unauthenticated, ex.StatusCode);
            Assert.Empty(storage.Calls);
        }

        [Fact]
        public async Task TransferActsForTheSessionsCharacterIDAndUser_NotANameInTheRequest()
        {
            var storage = new FakeStorage();
            var session = Session("A", A);

            await CreateService(storage, session)
                .SendGuildMsg(StorageMessage(Customer, GuildGuid, true, "Item.Potion", 3, "Someone", "Else"), new CallContext(Customer));

            var call = Assert.Single(storage.Calls);
            Assert.Equal(Customer, call.Caller.CustomerGUID);
            Assert.Equal(A, call.Caller.CharacterID);
            Assert.Equal(session.UserGuid, call.Caller.UserGUID);
            Assert.Equal(GuildGuid, call.Guild);
            Assert.True(call.Deposit);
            Assert.Equal(3, Assert.Single(call.Items).Quantity);
        }

        [Theory]
        [InlineData("not_owner", StatusCode.PermissionDenied)]
        [InlineData("not_member", StatusCode.PermissionDenied)]
        [InlineData("insufficient_items", StatusCode.FailedPrecondition)]
        [InlineData("item_locked", StatusCode.FailedPrecondition)]
        [InlineData("insufficient_storage", StatusCode.FailedPrecondition)]
        [InlineData("inventory_full", StatusCode.FailedPrecondition)]
        [InlineData("bad_request", StatusCode.InvalidArgument)]
        [InlineData("in_world", StatusCode.FailedPrecondition)]
        [InlineData("first_login_pending", StatusCode.FailedPrecondition)]
        [InlineData("transfer_id_reused", StatusCode.AlreadyExists)]
        [InlineData("bag_displaced", StatusCode.FailedPrecondition)]
        [InlineData("no_inventory", StatusCode.FailedPrecondition)]
        [InlineData("multiple_inventories", StatusCode.FailedPrecondition)]
        public async Task RepositoryRefusal_MapsToStatus_AndNotifiesNobody(string reason, StatusCode expected)
        {
            var storage = new FakeStorage { Fixed = new GuildStorageTransferResult { Success = false, ReasonCode = reason } };
            using var a = Register(Customer, A);

            var ex = await Assert.ThrowsAsync<RpcException>(() => CreateService(storage, Session("A", A))
                .SendGuildMsg(StorageMessage(Customer, GuildGuid, false, "Item.Potion", 1, "A"), new CallContext(Customer)));

            Assert.Equal(expected, ex.StatusCode);
            Assert.Empty(await a.Delivered());
        }

        [Fact]
        public async Task Update_GoesToTheGuildsMembersByCharacterID_NotToRequestGuildMembers_NorNames_NorOtherTenants()
        {
            var storage = new FakeStorage { Members = { (A, "A"), (B, "B") }, Stored = 6 };
            using var a = Register(Customer, A, "A");
            using var b = Register(Customer, B, "b");
            using var outsider = Register(Customer, Outsider, "Outsider");
            // Same name as a member, but no verified character: never a storage recipient.
            using var unverifiedA = Register(Customer, 0, "A");
            using var otherTenantB = Register(Guid.NewGuid(), B, "B");

            await CreateService(storage, Session("A", A))
                .SendGuildMsg(StorageMessage(Customer, GuildGuid, false, "Item.Potion", 4, "Outsider"), new CallContext(Customer));

            Assert.Empty(await outsider.Delivered());
            Assert.Empty(await unverifiedA.Delivered());
            Assert.Empty(await otherTenantB.Delivered());
            foreach (var member in new[] { a, b })
            {
                GuildToSend update = Assert.Single(await member.Delivered());
                Assert.Equal(GuildAction.MessageTypeStorageWithdraw, update.GuildAction);
                Assert.Equal(GuildGuid.ToString("N"), update.GuildInfo.GuildGuid);
                Assert.Equal(6, Assert.Single(update.GuildBank.GuildCurrentStoredItems).GuildItemQuantity);
                Assert.Equal(1, update.GuildBank.GuildStorageVersion);
                Assert.Equal(new[] { "A", "B" }, update.GuildMembers.Select(m => m.CharName));
            }
        }

        /// <summary>
        /// Transfers that overlap commit in one order (their storage versions) and reach publication in another. Each
        /// stream gets one write at a time, only ever newer snapshots, and ends on the newest; every call succeeds.
        /// </summary>
        [Fact]
        public async Task OverlappingTransfers_WriteEachStreamOneAtATime_InVersionOrder()
        {
            var storage = new FakeStorage { Members = { (A, "A"), (B, "B") }, RandomDelay = true };
            using var a = Register(Customer, A);
            using var b = Register(Customer, B);
            foreach (var stream in new[] { a, b })
            {
                stream.BeforeWrite = _ => Task.Delay(1);
            }

            GuildService service = CreateService(storage, Session("A", A));
            await Task.WhenAll(Enumerable.Range(0, 40).Select(_ => Task.Run(() =>
                service.SendGuildMsg(StorageMessage(Customer, GuildGuid, true, "Item.Potion", 1), new CallContext(Customer)))));

            Assert.Equal(40, storage.Calls.Count);
            foreach (var stream in new[] { a, b })
            {
                List<long> versions = (await stream.Delivered()).Select(m => m.GuildBank.GuildStorageVersion).ToList();
                Assert.Equal(0, stream.OverlappingWrites);
                Assert.NotEmpty(versions);
                Assert.Equal(versions.OrderBy(v => v).Distinct(), versions);
                Assert.Equal(40, versions.Last());
            }
        }

        /// <summary>
        /// A member whose stream fails during delivery: the transfer has committed, so the call still succeeds, the other
        /// member still gets the update, and only the broken stream stops.
        /// </summary>
        [Fact]
        public async Task StreamThatFailsDuringDelivery_DoesNotFailTheCommittedTransfer()
        {
            var storage = new FakeStorage { Members = { (A, "A"), (B, "B") } };
            using var a = Register(Customer, A);
            using var b = Register(Customer, B);
            a.BeforeWrite = _ => throw new InvalidOperationException("Can't write the message because the request is complete.");
            GuildService service = CreateService(storage, Session("A", A));

            await service.SendGuildMsg(StorageMessage(Customer, GuildGuid, true, "Item.Potion", 1), new CallContext(Customer));
            await a.Run.WaitAsync(TimeSpan.FromSeconds(30));
            await service.SendGuildMsg(StorageMessage(Customer, GuildGuid, true, "Item.Potion", 1), new CallContext(Customer));

            Assert.Equal(2, storage.Calls.Count);
            Assert.Equal(new long[] { 1, 2 }, (await b.Delivered()).Select(m => m.GuildBank.GuildStorageVersion));
            Assert.Empty(await a.Delivered());
            Assert.False(a.Client.Enqueue(new GuildToSend()));
        }

        /// <summary>
        /// The legacy settings read throws here (the default characters double), as it fails on Postgres.
        /// A transfer commits while a member is registering, after its first snapshot read and before that snapshot is
        /// queued. The newer update is queued first; registration then reads again rather than send older storage after it.
        /// </summary>
        [Fact]
        public async Task Registration_RacingATransfer_NeverSendsOlderStorageAfterNewer()
        {
            var storage = new FakeStorage { Members = { (A, "A"), (B, "B") }, Stored = 6 };
            GuildService transferService = CreateService(storage, Session("A", A));
            storage.BeforeSnapshot = async attempt =>
            {
                if (attempt == 1)
                {
                    // Storage moves to version 1 between this read (version 0) and its queueing.
                    storage.SnapshotVersionOverride = 0;
                    await transferService.SendGuildMsg(StorageMessage(Customer, GuildGuid, true, "Item.Potion", 1), new CallContext(Customer));
                }
                else
                {
                    storage.SnapshotVersionOverride = null;
                }
            };

            using var cancel = new CancellationTokenSource();
            var stream = new RecordingStream();
            Task registration = CreateService(storage, Session("B", B))
                .RegisterGuild(new GuildRegister { CustomerGuid = Customer.ToString(), UserId = "b", UserName = "B" }, stream,
                    new CallContext(Customer, cancellationToken: cancel.Token));

            List<GuildToSend> written = await stream.WaitFor(2);
            cancel.Cancel();
            await registration.WaitAsync(TimeSpan.FromSeconds(30));

            Assert.Equal(new[] { GuildAction.MessageTypeStorageDeposit, GuildAction.MessageTypeInitial }, written.Select(m => m.GuildAction));
            Assert.All(written, m => Assert.Equal(1, m.GuildBank.GuildStorageVersion));
            Assert.Equal(2, storage.SnapshotReads);
            Assert.DoesNotContain(GuildService.Clients.Snapshot(), c => c.Id == "b");
        }

        /// <summary>
        /// A RegisterGuild stream is bound to the session that opened it. Once that session is revoked (logout, replacement
        /// login), has expired, or has selected another character, the next update is not written: the stream ends with
        /// Unauthenticated and leaves the registry, while the transfer that produced the update still succeeds.
        /// </summary>
        [Theory]
        [InlineData("revoked")]
        [InlineData("expired")]
        [InlineData("other_character")]
        [InlineData("other_user")]
        public async Task OpenStream_WhoseSessionEnded_GetsNoMoreStorage_AndEnds(string change)
        {
            string id = Guid.NewGuid().ToString("N");
            var storage = new FakeStorage { Members = { (A, "A"), (B, "B") }, Stored = 6 };
            GetUserSession registered = Session("B", B);
            var (users, stub) = MutableSession(registered);
            using var cancel = new CancellationTokenSource();
            var stream = new RecordingStream();
            Task registration = CreateService(storage, users)
                .RegisterGuild(new GuildRegister { CustomerGuid = Customer.ToString(), UserId = id, UserName = "B" }, stream,
                    new CallContext(Customer, cancellationToken: cancel.Token));
            Assert.Equal(GuildAction.MessageTypeInitial, Assert.Single(await stream.WaitFor(1)).GuildAction);

            stub.Session = change switch
            {
                "revoked" => null,
                "expired" => WithExpiry(Session("B", B, registered.UserGuid), DateTime.UtcNow.AddMinutes(-1)),
                "other_character" => Session("B2", B + 50, registered.UserGuid),
                _ => Session("B", B)
            };
            await CreateService(storage, Session("A", A))
                .SendGuildMsg(StorageMessage(Customer, GuildGuid, false, "Item.Potion", 1), new CallContext(Customer));

            var ex = await Assert.ThrowsAsync<RpcException>(() => registration.WaitAsync(TimeSpan.FromSeconds(30)));
            Assert.Equal(StatusCode.Unauthenticated, ex.StatusCode);
            Assert.Single(await stream.WaitFor(0));
            Assert.Single(storage.Calls);
            Assert.DoesNotContain(GuildService.Clients.Snapshot(), c => c.Id == id);
        }

        /// <summary>The session is unchanged: the stream keeps receiving storage, and closing it is a normal end.</summary>
        [Fact]
        public async Task OpenStream_WhoseSessionStillHolds_KeepsReceivingStorage()
        {
            string id = Guid.NewGuid().ToString("N");
            var storage = new FakeStorage { Members = { (A, "A"), (B, "B") } };
            GetUserSession registered = WithExpiry(Session("B", B), DateTime.UtcNow.AddHours(1));
            var (users, _) = MutableSession(registered);
            using var cancel = new CancellationTokenSource();
            var stream = new RecordingStream();
            Task registration = CreateService(storage, users)
                .RegisterGuild(new GuildRegister { CustomerGuid = Customer.ToString(), UserId = id, UserName = "B" }, stream,
                    new CallContext(Customer, cancellationToken: cancel.Token));
            await stream.WaitFor(1);

            await CreateService(storage, Session("A", A))
                .SendGuildMsg(StorageMessage(Customer, GuildGuid, true, "Item.Potion", 1), new CallContext(Customer));

            List<GuildToSend> written = await stream.WaitFor(1);
            cancel.Cancel();
            await registration.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal(new[] { GuildAction.MessageTypeInitial, GuildAction.MessageTypeStorageDeposit }, written.Select(m => m.GuildAction));
        }

        /// <summary>With nothing to deliver, the stream still ends when its session expires.</summary>
        [Fact]
        public async Task OpenStream_EndsAtItsSessionsExpiry_WithoutTraffic()
        {
            string id = Guid.NewGuid().ToString("N");
            var storage = new FakeStorage { Members = { (B, "B") } };
            var (users, _) = MutableSession(WithExpiry(Session("B", B), DateTime.UtcNow.AddMilliseconds(500)));
            var stream = new RecordingStream();

            Task registration = CreateService(storage, users)
                .RegisterGuild(new GuildRegister { CustomerGuid = Customer.ToString(), UserId = id, UserName = "B" }, stream,
                    new CallContext(Customer));

            var ex = await Assert.ThrowsAsync<RpcException>(() => registration.WaitAsync(TimeSpan.FromSeconds(30)));
            Assert.Equal(StatusCode.Unauthenticated, ex.StatusCode);
            Assert.DoesNotContain(GuildService.Clients.Snapshot(), c => c.Id == id);
        }

        /// <summary>
        /// One guild message that lists B a thousand times queues once on B's stream, and never on a stream of another
        /// tenant's character of that name. B is slow to read, so everything queued is still waiting when a storage update
        /// follows; B's stream stays open and receives it.
        /// </summary>
        [Fact]
        public async Task GuildMessageThatRepeatsARecipient_IsQueuedOnce_WithinTheTenant_AndTheStreamStaysOpen()
        {
            var storage = new FakeStorage { Members = { (A, "A"), (B, "B") } };
            using var b = Register(Customer, B, "B");
            using var otherTenantB = Register(Guid.NewGuid(), B, "B");
            var reading = new TaskCompletionSource();
            b.BeforeWrite = _ => reading.Task;
            var characters = System.Reflection.DispatchProxy.Create<ICharactersRepository, EchoGuild>();
            GuildService service = CreateService(storage, Session("A", A), characters);
            var message = new GuildToSend { CustomerGuid = Customer.ToString(), GuildAction = GuildAction.MessageTypeAbility };
            message.GuildMembers.Add(Enumerable.Repeat(new GuildMemberInfo { CharName = "B" }, 1000));

            await service.SendGuildMsg(message, new CallContext(Customer));
            await service.SendGuildMsg(StorageMessage(Customer, GuildGuid, true, "Item.Potion", 1), new CallContext(Customer));
            reading.SetResult();

            Assert.Equal(new[] { GuildAction.MessageTypeAbility, GuildAction.MessageTypeStorageDeposit },
                (await b.Delivered()).Select(m => m.GuildAction));
            Assert.False(b.Run.IsCompleted);
            Assert.Empty(await otherTenantB.Delivered());
        }

        /// <summary>
        /// The same flood as separate calls: past ClientInfo.MessageCapacity waiting messages the rest are dropped, so B's
        /// stream stays open with room for storage. Once B has read them it takes messages again.
        /// </summary>
        [Fact]
        public async Task FloodOfGuildMessages_IsCapped_AndCannotCloseAMembersStream()
        {
            var storage = new FakeStorage { Members = { (A, "A"), (B, "B") } };
            using var b = Register(Customer, B, "B");
            var reading = new TaskCompletionSource();
            b.BeforeWrite = _ => reading.Task;
            GuildService service = CreateService(storage, Session("A", A));
            var ask = new GuildToSend { CustomerGuid = Customer.ToString(), GuildAction = GuildAction.MessageTypeAsk };
            ask.GuildMembers.Add(new GuildMemberInfo { CharName = "A" });
            ask.GuildMembers.Add(new GuildMemberInfo { CharName = "B" });

            for (int i = 0; i < 1000; i++)
            {
                await service.SendGuildMsg(ask, new CallContext(Customer));
            }
            await service.SendGuildMsg(StorageMessage(Customer, GuildGuid, true, "Item.Potion", 1), new CallContext(Customer));
            reading.SetResult();

            List<GuildToSend> delivered = await b.Delivered();
            // One more than the cap when the stream had already taken the first message off its outbox.
            Assert.InRange(delivered.Count(m => m.GuildAction == GuildAction.MessageTypeAsk), 1, ClientInfo.MessageCapacity + 1);
            Assert.Equal(GuildAction.MessageTypeStorageDeposit, delivered.Last().GuildAction);
            Assert.False(b.Run.IsCompleted);

            await service.SendGuildMsg(ask, new CallContext(Customer));
            Assert.Equal(GuildAction.MessageTypeAsk, (await b.Delivered()).Last().GuildAction);
        }

        /// <summary>A characters repository whose guild changes succeed with the request's own member list.</summary>
        public class EchoGuild : System.Reflection.DispatchProxy
        {
            protected override object Invoke(System.Reflection.MethodInfo targetMethod, object[] args) =>
                targetMethod.Name == nameof(ICharactersRepository.AddGuildAbilities)
                    ? Task.FromResult((GuildToSend)args[1])
                    : throw new NotSupportedException(targetMethod.Name);
        }

        private static GetUserSession WithExpiry(GetUserSession session, DateTime expiresAt)
        {
            session.ExpiresAt = expiresAt;
            return session;
        }

        private static (IUsersRepository Users, SessionStub Stub) MutableSession(GetUserSession session)
        {
            var users = System.Reflection.DispatchProxy.Create<IUsersRepository, SessionStub>();
            var stub = (SessionStub)(object)users;
            stub.Session = session;
            return (users, stub);
        }

        private sealed class FakeStorage : IGuildStorageRepository
        {
            private long _version;
            private int _snapshotReads;

            public ConcurrentQueue<(GuildStorageCaller Caller, Guid TransferID, Guid Guild, bool Deposit, IReadOnlyList<GuildStorageTransferItem> Items)> Calls { get; } = new();

            public GuildStorageTransferResult Fixed { get; set; }
            public List<(int CharacterID, string CharName)> Members { get; } = new();
            public int Stored { get; set; } = 1;
            public bool RandomDelay { get; set; }
            public Func<int, Task> BeforeSnapshot { get; set; }
            public long? SnapshotVersionOverride { get; set; }
            public int SnapshotReads => _snapshotReads;

            private GuildStorageSnapshot Snapshot(long version) => new GuildStorageSnapshot
            {
                GuildGuid = GuildGuid,
                StorageVersion = version,
                StoredItems = new List<GuildStorageEntry> { new GuildStorageEntry { ItemIDTag = "Item.Potion", Quantity = Stored, CustomData = "" } },
                Members = Members.Select(m => new GuildStorageMember { CharacterID = m.CharacterID, CharName = m.CharName }).ToList()
            };

            public async Task<GuildStorageSnapshot> GetSnapshotForCharacter(GuildStorageCaller caller)
            {
                int attempt = Interlocked.Increment(ref _snapshotReads);
                if (BeforeSnapshot != null)
                {
                    await BeforeSnapshot(attempt);
                }
                return Snapshot(SnapshotVersionOverride ?? Interlocked.Read(ref _version));
            }

            public async Task<GuildStorageTransferResult> Transfer(GuildStorageCaller caller, Guid transferID, Guid guildGuid, bool deposit,
                IReadOnlyList<GuildStorageTransferItem> items)
            {
                Calls.Enqueue((caller, transferID, guildGuid, deposit, items));
                if (Fixed != null)
                {
                    return Fixed;
                }

                // The version is fixed at "commit"; the delay after it stands for the time until publication.
                long version = Interlocked.Increment(ref _version);
                if (RandomDelay)
                {
                    await Task.Delay(Random.Shared.Next(0, 15));
                }
                return new GuildStorageTransferResult { Success = true, Snapshot = Snapshot(version) };
            }
        }
    }
}
