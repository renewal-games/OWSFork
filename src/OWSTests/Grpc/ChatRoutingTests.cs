using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using ChatServiceApp.Protos;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OWSChat.Service;
using OWSData.Models.Composites;
using OWSData.Models.StoredProcs;
using OWSData.Repositories.Interfaces;
using OWSShared.Grpc;
using OWSTests.Party;
using Xunit;

namespace OWSTests.Grpc
{
    [Collection(SessionAuthEnvironmentCollection.Name)]
    public class ChatRoutingTests : IDisposable
    {
        private readonly string _previous = Environment.GetEnvironmentVariable(GrpcSessionAuth.RequireSessionAuthVariable);

        public ChatRoutingTests() => Environment.SetEnvironmentVariable(GrpcSessionAuth.RequireSessionAuthVariable, "true");
        public void Dispose() => Environment.SetEnvironmentVariable(GrpcSessionAuth.RequireSessionAuthVariable, _previous);

        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        public async Task AccountCap_NewestReplacesOldest_LeavesGlobalSlotForAnotherAccount(bool waitingForFirstFrame, bool blockedWrite)
        {
            using var settings = new Settings(("OWS_GRPC_MAX_CONNECTIONS", "3"));
            await using var chat = new ChatHarness();
            var user = Guid.NewGuid();
            var oldest = waitingForFirstFrame ? chat.Start("A", user: user, firstFrame: false) : await chat.Connect("A", user: user);
            oldest.ExpectedFailure = true;
            var second = await chat.Connect("A", user: user);
            if (blockedWrite)
            {
                oldest.BlockWrites = true;
                await second.Send(ChatType.MessageTypeGeneral, "start blocked write");
                await oldest.WriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            var newest = await chat.Connect("A", user: user);
            // The oldest stream ends even while its write is stuck, and says why.
            var error = await Assert.ThrowsAsync<RpcException>(() => oldest.Running.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(StatusCode.Aborted, error.StatusCode);
            Assert.False(second.Running.IsCompleted);
            Assert.False(newest.Running.IsCompleted);
            var b = await chat.Connect("B");
            await newest.Send(ChatType.MessageTypeGeneral, "reconnected");
            await chat.Finish();
            Assert.Equal("reconnected", Assert.Single(b.Written).Chat.Text);
        }

        [Fact]
        public async Task AccountCap_ReplacementGetsInWhileTheGlobalPoolIsFull_AndSlotsBalance()
        {
            using var settings = new Settings(("OWS_GRPC_MAX_CONNECTIONS", "2"));
            await using var chat = new ChatHarness();
            var user = Guid.NewGuid();
            var oldest = await chat.Connect("A", user: user);
            oldest.ExpectedFailure = true;
            var second = await chat.Connect("A", user: user);

            // The pool is full: another account is refused, but A's third stream replaces its oldest.
            await AssertRefused(chat.Start("B"), StatusCode.ResourceExhausted);
            var newest = await chat.Connect("A", user: user);
            var error = await Assert.ThrowsAsync<RpcException>(() => oldest.Running.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(StatusCode.Aborted, error.StatusCode);
            Assert.False(second.Running.IsCompleted);
            Assert.False(newest.Running.IsCompleted);

            // The oldest stream's slot moved to the newest rather than being copied: the pool is still full...
            await AssertRefused(chat.Start("C"), StatusCode.ResourceExhausted);

            // ...and once A's streams end, exactly two slots come back.
            second.Complete();
            newest.Complete();
            await Task.WhenAll(second.Running, newest.Running).WaitAsync(TimeSpan.FromSeconds(5));
            await chat.Connect("D");
            await chat.Connect("E");
            await AssertRefused(chat.Start("F"), StatusCode.ResourceExhausted);
        }

        [Fact]
        public async Task StalledSessionLookup_HoldsNoStreamSlot_TimesOut_AndLookupsAreBounded()
        {
            using var settings = new Settings(("OWS_CHAT_HANDSHAKE_TIMEOUT_SECONDS", "1"),
                ("OWS_GRPC_MAX_CONNECTIONS", "1"), ("OWS_CHAT_MAX_PENDING_SESSION_LOOKUPS", "2"));
            await using var chat = new ChatHarness();
            var stall = new TaskCompletionSource<GetUserSession>();
            try
            {
                var stalled = chat.Start("A", lookup: stall.Task);
                stalled.ExpectedFailure = true;

                // A lookup in progress holds no stream slot: B still gets the only one. (B comes from another
                // address: with two lookups in all, one address may hold only one.)
                var b = await chat.Connect("B", peer: "ipv4:127.0.0.3:1");

                // Lookups have their own bound: with two stalled, the next stream is refused before its lookup.
                // (One address may hold all but one of them, so the second comes from another address.)
                var stalledToo = chat.Start("C", lookup: stall.Task, peer: "ipv4:127.0.0.2:1");
                stalledToo.ExpectedFailure = true;
                Assert.Contains("session checks", (await AssertRefused(chat.Start("D"), StatusCode.ResourceExhausted)).Status.Detail);

                // The stalled streams give up after the handshake timeout.
                foreach (var waiting in new[] { stalled, stalledToo })
                {
                    var timedOut = await Assert.ThrowsAsync<RpcException>(() => waiting.Running.WaitAsync(TimeSpan.FromSeconds(5)));
                    Assert.Equal(StatusCode.DeadlineExceeded, timedOut.StatusCode);
                }

                // Their lookup slots stay taken until the queries themselves finish, and then come back.
                await AssertRefused(chat.Start("E"), StatusCode.ResourceExhausted);
                stall.SetResult(null);
                b.Complete();
                await b.Running.WaitAsync(TimeSpan.FromSeconds(5));
                await chat.ConnectOnceALookupSlotIsFree("F");
            }
            finally
            {
                stall.TrySetResult(null);
            }
        }

        [Fact]
        public async Task StalledBanRead_HoldsOnlyItsLookupSlot_IsCancelled_AndTimesOut()
        {
            using var settings = new Settings(("OWS_CHAT_HANDSHAKE_TIMEOUT_SECONDS", "1"),
                ("OWS_GRPC_MAX_CONNECTIONS", "1"), ("OWS_CHAT_MAX_PENDING_SESSION_LOOKUPS", "1"));
            await using var chat = new ChatHarness();
            // A database that ignores the cancel: the ban read runs on after its stream has given up.
            var stall = new TaskCompletionSource<ActiveSanctions>();
            var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            chat.Sanctions = FakeRepository.Create<ISanctionsRepository>((_, args) =>
            {
                ((CancellationToken)args[2]).Register(() => cancelled.TrySetResult());
                return stall.Task;
            });
            try
            {
                // The session is live, so only the ban read is left. It runs under the stream's lookup slot.
                var stalled = chat.Start("A");
                stalled.ExpectedFailure = true;
                Assert.Contains("session checks", (await AssertRefused(chat.Start("B"), StatusCode.ResourceExhausted)).Status.Detail);

                // The handshake timeout covers it: the stream gives up and asks the repository to stop.
                var timedOut = await Assert.ThrowsAsync<RpcException>(() => stalled.Running.WaitAsync(TimeSpan.FromSeconds(5)));
                Assert.Equal(StatusCode.DeadlineExceeded, timedOut.StatusCode);
                await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));

                // The slot stays taken until the read itself ends.
                await AssertRefused(chat.Start("C"), StatusCode.ResourceExhausted);
                chat.Sanctions = ChatBanTests.NoSanctions();
                stall.SetResult(new ActiveSanctions());
                await chat.ConnectOnceALookupSlotIsFree("D");
            }
            finally
            {
                stall.TrySetResult(new ActiveSanctions());
            }
        }

        [Fact]
        public async Task DroppedCallsKeepTheirLookupSlotsUntilTheQueryEnds_SoOneAddressCannotTakeThePool()
        {
            using var settings = new Settings(("OWS_CHAT_MAX_PENDING_SESSION_LOOKUPS", "3"),
                ("OWS_CHAT_MAX_PENDING_SESSION_LOOKUPS_PER_IP", "2"));
            await using var chat = new ChatHarness();
            const string flooder = "ipv4:10.0.0.1:4000";
            // A database that ignores the cancel: each query runs on after its call is dropped.
            var stall = new TaskCompletionSource<GetUserSession>();
            try
            {
                for (int i = 0; i < 2; i++)
                {
                    using var drop = new CancellationTokenSource();
                    var dropped = chat.Start("X" + i, lookup: stall.Task, peer: $"ipv4:10.0.0.1:{4001 + i}", call: drop.Token);
                    dropped.ExpectedFailure = true;
                    drop.Cancel();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => dropped.Running.WaitAsync(TimeSpan.FromSeconds(5)));
                }

                // Dropping the call asked the repository to stop each query.
                Assert.Equal(2, chat.Sessions.LookupTokens.Count);
                Assert.All(chat.Sessions.LookupTokens, token => Assert.True(token.IsCancellationRequested));

                // The calls and their address slots are gone, but the queries still hold the address's lookup slots.
                Assert.Contains("session checks",
                    (await AssertRefused(chat.Start("X2", peer: flooder), StatusCode.ResourceExhausted)).Status.Detail);

                // Another address still authenticates, as does another stream on it while that one is open.
                await chat.Connect("Y", peer: "ipv4:10.0.0.2:4000");
                await chat.Connect("Z", peer: "ipv4:10.0.0.2:4001");

                // Once the queries finish, the first address gets its slots back.
                stall.SetResult(null);
                await chat.ConnectOnceALookupSlotIsFree("X3", peer: flooder);
            }
            finally
            {
                stall.TrySetResult(null);
            }
        }

        private static async Task<RpcException> AssertRefused(Connection connection, StatusCode status)
        {
            connection.ExpectedFailure = true;
            var error = await Assert.ThrowsAsync<RpcException>(() => connection.Running.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(status, error.StatusCode);
            return error;
        }

        [Fact]
        public async Task AccountBudget_IsSharedAcrossStreams_AndSurvivesReconnect()
        {
            using var settings = new Settings(("OWS_GRPC_MSGS_PER_WINDOW", "20"), ("OWS_GRPC_RATE_WINDOW_SECONDS", "60"));
            await using var chat = new ChatHarness();
            var user = Guid.NewGuid();
            var a1 = await chat.Connect("A", user: user);
            var a2 = await chat.Connect("A", user: user);
            var b = await chat.Connect("B");
            for (int i = 0; i < 11; i++)
            {
                await a1.Send(ChatType.MessageTypeGeneral, "one");
                await a2.Send(ChatType.MessageTypeGeneral, "two");
            }
            a1.ExpectedFailure = true;
            var replacement = await chat.Connect("A", user: user);
            Assert.Equal(StatusCode.Aborted,
                (await Assert.ThrowsAsync<RpcException>(() => a1.Running.WaitAsync(TimeSpan.FromSeconds(5)))).StatusCode);
            await replacement.Send(ChatType.MessageTypeGeneral, "over budget after eviction");
            a2.Complete();
            replacement.Complete();
            await Task.WhenAll(a2.Running, replacement.Running);
            var reconnected = await chat.Connect("A", user: user);
            await reconnected.Send(ChatType.MessageTypeGeneral, "over budget after reconnect");
            await chat.Finish();
            Assert.Equal(20, b.Written.Count);
            Assert.DoesNotContain(b.Written, m => m.Chat.Text.Contains("over budget"));
        }

        [Fact]
        public async Task FirstFrameTimeout_ReleasesAllAdmissionSlots()
        {
            using var settings = new Settings(("OWS_CHAT_HANDSHAKE_TIMEOUT_SECONDS", "1"),
                ("OWS_GRPC_MAX_CONNECTIONS", "1"), ("OWS_CHAT_MAX_STREAMS_PER_USER", "1"), ("OWS_CHAT_MAX_STREAMS_PER_IP", "1"));
            await using var chat = new ChatHarness();
            var idle = chat.Start("A", firstFrame: false);
            idle.ExpectedFailure = true;
            var error = await Assert.ThrowsAsync<RpcException>(() => idle.Running.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(StatusCode.DeadlineExceeded, error.StatusCode);
            // Another account: A itself could get in by inheriting slots that had leaked.
            await chat.Connect("B");
        }

        [Fact]
        public async Task ReplacedAndDroppedStreams_KeepTheAccountsQuerySlotUntilTheirQueryEnds()
        {
            using var settings = new Settings(("OWS_GRPC_RATE_WINDOW_SECONDS", "1"));
            await using var chat = new ChatHarness();
            var user = Guid.NewGuid();
            // A database that ignores the cancel: the query runs on after its stream has ended.
            var stall = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            chat.Membership.Stall = stall.Task;
            chat.Membership.Set(ChatType.MessageTypeParty, chat.Customer, "A", "A");
            try
            {
                var oldest = await chat.Connect("A", user: user);
                oldest.ExpectedFailure = true;
                _ = oldest.Queue(PartyMessage("oldest"));
                CancellationToken query = await chat.Membership.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

                using var drop = new CancellationTokenSource();
                var others = new[]
                {
                    await chat.Connect("A", user: user, call: drop.Token),
                    await chat.Connect("A", user: user, call: drop.Token)
                };
                await Assert.ThrowsAsync<RpcException>(() => oldest.Running.WaitAsync(TimeSpan.FromSeconds(5)));
                Assert.True(query.IsCancellationRequested); // the replacement asked the repository to stop

                // The account's other streams wait for that query rather than starting their own.
                foreach (var other in others)
                    _ = other.Queue(PartyMessage("other"));
                await Task.Delay(200);
                Assert.Equal(1, chat.Membership.Running);

                // Closing every stream and waiting out the retained budget doesn't free the slot either.
                drop.Cancel();
                await Task.WhenAll(others.Select(o => o.Running)).WaitAsync(TimeSpan.FromSeconds(5));
                await Task.Delay(1200);
                await chat.Connect("B"); // sweeps accounts that are no longer in use
                var reconnected = await chat.Connect("A", user: user);
                Task sent = reconnected.Queue(PartyMessage("reconnected"));
                await Task.Delay(200);
                Assert.Equal(1, chat.Membership.Running);

                // Once it ends, the account can send again.
                stall.SetResult();
                await sent.WaitAsync(TimeSpan.FromSeconds(5));
                await chat.Finish();
                Assert.Equal("reconnected", Assert.Single(reconnected.Written).Chat.Text);
            }
            finally
            {
                stall.TrySetResult();
            }

            static ClientMessage PartyMessage(string text) => new()
            {
                MesssageType = ChatType.MessageTypeParty,
                Chat = new ClientMessageChat { Text = text }
            };
        }

        [Fact]
        public async Task AddressCap_IgnoresSourcePort_AndAStreamStillAuthenticatingHoldsNoAddressSlot()
        {
            using var settings = new Settings(("OWS_CHAT_MAX_STREAMS_PER_IP", "1"));
            await using var chat = new ChatHarness();
            var stall = new TaskCompletionSource<GetUserSession>();
            try
            {
                // A stream whose session lookup is still running holds only a lookup slot...
                var authenticating = chat.Start("P", lookup: stall.Task, peer: "ipv4:10.2.0.1:1");
                authenticating.ExpectedFailure = true;
                // ...so the address's only stream slot is still free.
                await chat.Connect("A", peer: "ipv4:10.2.0.1:2");

                // Now the address is full for another account, whatever its source port; other addresses are not.
                await AssertRefused(chat.Start("B", peer: "ipv4:10.2.0.1:3"), StatusCode.ResourceExhausted);
                await chat.Connect("C", peer: "ipv4:10.2.0.2:1");
            }
            finally
            {
                stall.TrySetResult(null);
            }
        }

        [Fact]
        public async Task AccountReplacement_InheritsTheAddressSlot_WhileTheAddressAndGlobalCapsAreFull()
        {
            using var settings = new Settings(("OWS_GRPC_MAX_CONNECTIONS", "2"), ("OWS_CHAT_MAX_STREAMS_PER_IP", "2"));
            await using var chat = new ChatHarness();
            var user = Guid.NewGuid();
            var oldest = await chat.Connect("A", user: user, peer: "ipv4:10.1.0.1:5000");
            oldest.ExpectedFailure = true;
            var second = await chat.Connect("A", user: user, peer: "ipv4:10.1.0.1:5001");

            // Both caps are full: another account is refused from A's address and from any other.
            await AssertRefused(chat.Start("B", peer: "ipv4:10.1.0.1:5002"), StatusCode.ResourceExhausted);
            await AssertRefused(chat.Start("C", peer: "ipv4:10.1.0.2:5000"), StatusCode.ResourceExhausted);

            // A's reconnect from the same address replaces its oldest stream and takes over both its slots.
            var newest = await chat.Connect("A", user: user, peer: "ipv4:10.1.0.1:5003");
            var error = await Assert.ThrowsAsync<RpcException>(() => oldest.Running.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(StatusCode.Aborted, error.StatusCode);
            Assert.False(second.Running.IsCompleted);
            Assert.False(newest.Running.IsCompleted);

            // The slots moved rather than being copied: both caps are still full for everyone else.
            await AssertRefused(chat.Start("B", peer: "ipv4:10.1.0.1:5004"), StatusCode.ResourceExhausted);
            await AssertRefused(chat.Start("C", peer: "ipv4:10.1.0.2:5001"), StatusCode.ResourceExhausted);

            // Once A's streams end, the address takes exactly two streams again.
            second.Complete();
            newest.Complete();
            await Task.WhenAll(second.Running, newest.Running).WaitAsync(TimeSpan.FromSeconds(5));
            await chat.Connect("B", peer: "ipv4:10.1.0.1:5005");
            await chat.Connect("D", peer: "ipv4:10.1.0.1:5006");
            await AssertRefused(chat.Start("E", peer: "ipv4:10.1.0.1:5007"), StatusCode.ResourceExhausted);
        }

        [Fact]
        public async Task AccountReplacement_FromAnotherFullAddress_IsRefusedAndReplacesNothing()
        {
            using var settings = new Settings(("OWS_GRPC_MAX_CONNECTIONS", "10"), ("OWS_CHAT_MAX_STREAMS_PER_IP", "1"));
            await using var chat = new ChatHarness();
            var user = Guid.NewGuid();
            var oldest = await chat.Connect("A", user: user, peer: "ipv4:10.4.0.1:1");
            oldest.ExpectedFailure = true;
            var second = await chat.Connect("A", user: user, peer: "ipv4:10.4.0.2:1");
            await chat.Connect("C", peer: "ipv4:10.4.0.3:1");

            // The oldest stream is on another address, so the reconnect needs a fresh slot on its own, which is full.
            // Refusing it leaves both of A's streams running.
            await AssertRefused(chat.Start("A", user: user, peer: "ipv4:10.4.0.3:2"), StatusCode.ResourceExhausted);
            Assert.False(oldest.Running.IsCompleted);
            Assert.False(second.Running.IsCompleted);

            // From the oldest stream's address it inherits that slot and gets in.
            var newest = await chat.Connect("A", user: user, peer: "ipv4:10.4.0.1:2");
            var error = await Assert.ThrowsAsync<RpcException>(() => oldest.Running.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(StatusCode.Aborted, error.StatusCode);
            Assert.False(newest.Running.IsCompleted);
        }

        [Fact]
        public async Task SessionLookups_FitInsideTheDatabasePool_AndOneAddressNeverTakesThemAll()
        {
            await using var chat = new ChatHarness();
            var stall = new TaskCompletionSource<GetUserSession>();
            // The Hetzner profile's pool: OWS_DB_MAX_POOL_SIZE=5.
            ChatService.UseDatabasePool("Host=localhost;Username=ows;Maximum Pool Size=5");
            try
            {
                // Five connections, two kept for established streams: three lookups at once, at most two per address.
                foreach (string peer in new[] { "ipv4:10.3.0.1:1", "ipv4:10.3.0.1:2", "ipv4:10.3.0.2:1" })
                    chat.Start("X", lookup: stall.Task, peer: peer).ExpectedFailure = true;

                Assert.Contains("session checks",
                    (await AssertRefused(chat.Start("Y", peer: "ipv4:10.3.0.1:3"), StatusCode.ResourceExhausted)).Status.Detail);
                Assert.Contains("session checks",
                    (await AssertRefused(chat.Start("Z", peer: "ipv4:10.3.0.3:1"), StatusCode.ResourceExhausted)).Status.Detail);
            }
            finally
            {
                ChatService.UseDatabasePool(null);
                stall.TrySetResult(null);
            }
        }

        private sealed class Settings : IDisposable
        {
            private readonly (string Name, string Value)[] _previous;
            public Settings(params (string Name, string Value)[] values)
            {
                _previous = values.Select(v => (v.Name, Environment.GetEnvironmentVariable(v.Name))).ToArray();
                foreach (var v in values) Environment.SetEnvironmentVariable(v.Name, v.Value);
            }
            public void Dispose()
            {
                foreach (var v in _previous) Environment.SetEnvironmentVariable(v.Name, v.Value);
            }
        }

        [Theory]
        [InlineData(ChatType.MessageTypeParty)]
        [InlineData(ChatType.MessageTypeGuild)]
        public async Task GroupChat_ReachesOnlyCurrentMembersOfSendersTenant_AndRejectsSoloSender(ChatType type)
        {
            await using var chat = new ChatHarness();
            var a = await chat.Connect("A");
            var b = await chat.Connect("B");
            var solo = await chat.Connect("C");
            var otherGroup = await chat.Connect("D");
            var otherTenant = await chat.Connect("B", Guid.NewGuid());
            chat.Membership.Set(type, chat.Customer, "A", "A", "b");
            chat.Membership.Set(type, chat.Customer, "D", "D");

            await a.Send(type, "private");
            await solo.Send(type, "must not broadcast");
            await chat.Finish();

            Assert.Equal("private", Assert.Single(a.Written).Chat.Text);
            var delivered = Assert.Single(b.Written);
            Assert.Equal(type, delivered.MessageType);
            Assert.Equal("A", delivered.PlayerName); // session identity, not the frame's spoofed name
            Assert.Equal("private", delivered.Chat.Text);
            Assert.Empty(otherGroup.Written);
            Assert.Empty(otherTenant.Written);
            var notice = Assert.Single(solo.Written);
            Assert.Equal("[Server]", notice.PlayerName);
            Assert.Equal(type, notice.MessageType);
            Assert.Contains(type == ChatType.MessageTypeParty ? "not in a party" : "not in a guild", notice.Chat.Text);
        }

        [Theory]
        [InlineData(ChatType.MessageTypeParty)]
        [InlineData(ChatType.MessageTypeGuild)]
        public async Task GroupChat_RechecksMembershipAfterRecipientAndSenderLeave(ChatType type)
        {
            await using var chat = new ChatHarness();
            var a = await chat.Connect("A");
            var b = await chat.Connect("B");
            chat.Membership.Set(type, chat.Customer, "A", "A", "B");
            await a.Send(type, "before leave");
            chat.Membership.Set(type, chat.Customer, "A", "A");
            await a.Send(type, "after B leaves");
            chat.Membership.Set(type, chat.Customer, "A");
            await a.Send(type, "after A leaves");
            await chat.Finish();

            Assert.Equal("before leave", Assert.Single(b.Written).Chat.Text);
            Assert.Equal(new[] { "before leave", "after B leaves" }, a.Written.Where(m => m.PlayerName == "A").Select(m => m.Chat.Text));
            Assert.Equal("[Server]", a.Written.Last().PlayerName);
        }

        [Theory]
        [InlineData(ChatType.MessageTypeParty)]
        [InlineData(ChatType.MessageTypeGuild)]
        public async Task GroupChat_FailsClosedWhenLookupFails(ChatType type)
        {
            await using var chat = new ChatHarness();
            var a = await chat.Connect("A");
            var b = await chat.Connect("B");
            chat.Membership.Failure = true;
            await a.Send(type, "must not broadcast");
            await chat.Finish();

            Assert.Empty(b.Written);
            Assert.Equal("[Server]", Assert.Single(a.Written).PlayerName);
            Assert.Contains("Unable to verify", a.Written[0].Chat.Text);
        }

        [Theory]
        [InlineData(ChatType.MessageTypeParty)]
        [InlineData(ChatType.MessageTypeGuild)]
        public async Task GroupChat_RejectsUntrustedStreamsWhenSessionAuthIsDisabled(ChatType type)
        {
            Environment.SetEnvironmentVariable(GrpcSessionAuth.RequireSessionAuthVariable, "false");
            await using var chat = new ChatHarness();
            var a = await chat.Connect("A");
            var b = await chat.Connect("B");
            await a.Send(type, "must not broadcast");
            await chat.Finish();

            Assert.Empty(b.Written);
            Assert.Equal("[Server]", Assert.Single(a.Written).PlayerName);
            Assert.Contains("Sign in", a.Written[0].Chat.Text);
        }

        [Theory]
        [InlineData(ChatType.MessageTypeGeneral)]
        [InlineData(ChatType.MessageTypeTrade)]
        [InlineData(ChatType.MessageTypeWhisper)]
        public async Task PublicAndWhisperRoutingStillWorks(ChatType type)
        {
            await using var chat = new ChatHarness();
            var a = await chat.Connect("A");
            var b = await chat.Connect("B");
            var c = await chat.Connect("C");
            await a.Send(type, "hello", "B");
            await chat.Finish();

            Assert.Equal("hello", Assert.Single(a.Written).Chat.Text);
            Assert.Equal("hello", Assert.Single(b.Written).Chat.Text);
            Assert.Equal(type == ChatType.MessageTypeWhisper ? 0 : 1, c.Written.Count);
        }

        [Fact]
        public async Task Whisper_DeliversAndEchoesOnlyWithinSendersCustomer()
        {
            await using var chat = new ChatHarness();
            var sender = await chat.Connect("A");
            var recipient = await chat.Connect("B");
            var otherCustomer = Guid.NewGuid();
            var otherSender = await chat.Connect("A", otherCustomer);
            var otherRecipient = await chat.Connect("B", otherCustomer);

            await sender.Send(ChatType.MessageTypeWhisper, "private", "B");
            await chat.Finish();

            Assert.Equal("private", Assert.Single(sender.Written).Chat.Text);
            Assert.Equal("private", Assert.Single(recipient.Written).Chat.Text);
            Assert.Empty(otherSender.Written);
            Assert.Empty(otherRecipient.Written);
        }

        [Fact]
        public async Task Whisper_DeliversAndEchoesWhenSessionAuthIsDisabled()
        {
            Environment.SetEnvironmentVariable(GrpcSessionAuth.RequireSessionAuthVariable, "false");
            await using var chat = new ChatHarness();
            var sender = await chat.Connect("A");
            var recipient = await chat.Connect("B");
            var bystander = await chat.Connect("C");

            await sender.Send(ChatType.MessageTypeWhisper, "private", "B");
            await chat.Finish();

            Assert.Equal("private", Assert.Single(sender.Written).Chat.Text);
            Assert.Equal("private", Assert.Single(recipient.Written).Chat.Text);
            Assert.Empty(bystander.Written);
        }

        [Theory]
        [InlineData(ChatType.MessageTypeGeneral)]
        [InlineData(ChatType.MessageTypeTrade)]
        [InlineData(ChatType.MessageTypeWhisper)]
        public async Task OverLengthText_IsRejectedBeforeFanOut_AndMaxLengthStillArrives(ChatType type)
        {
            await using var chat = new ChatHarness();
            var a = await chat.Connect("A");
            var b = await chat.Connect("B");
            string atLimit = new string('x', ChatService.MaxMessageLength);
            string overLimit = new string('y', ChatService.MaxMessageLength + 1);

            await a.Send(type, "  " + atLimit + "  ", "B"); // the limit applies after trimming
            await a.Send(type, overLimit, "B");
            await chat.Finish();

            Assert.Equal(atLimit, Assert.Single(b.Written).Chat.Text);
            Assert.Equal(2, a.Written.Count);
            Assert.Equal(atLimit, a.Written[0].Chat.Text);
            Assert.Equal("[Server]", a.Written[1].PlayerName);
            Assert.Contains(ChatService.MaxMessageLength.ToString(), a.Written[1].Chat.Text);
            Assert.DoesNotContain(a.Written.Concat(b.Written), m => m.Chat.Text.Contains(overLimit));
        }

        [Theory]
        [InlineData(null, "session_missing_or_expired")]
        [InlineData("Different character", "character_mismatch")]
        public async Task SessionInvalidatedWhileIdle_EndsTheCallAndStopsChat(string newCharacterName, string expectedCause)
        {
            using var log = new RejectionLog();
            var users = DispatchProxy.Create<IUsersRepository, SessionRepository>();
            var sessions = ((SessionRepository)(object)users).Sessions;
            Guid customer = Guid.NewGuid();
            Guid sessionA = Guid.NewGuid();
            Guid sessionB = Guid.NewGuid();
            Guid userA = Guid.NewGuid();
            sessions[sessionA] = new GetUserSession { SelectedCharacterName = "A", UserGuid = userA };
            sessions[sessionB] = new GetUserSession { SelectedCharacterName = "B", UserGuid = Guid.NewGuid() };

            // Kestrel delivers the final gRPC status while the client's request body is still open.
            using IHost host = await new HostBuilder()
                .ConfigureWebHost(web => web
                    .UseKestrel(options => options.Listen(IPAddress.Loopback, 0, listen => listen.Protocols = HttpProtocols.Http2))
                    .ConfigureServices(services =>
                    {
                        services.AddRouting();
                        services.AddGrpc().AddServiceOptions<ChatService>(ChatService.ConfigureGrpc);
                        services.AddSingleton<ChatService>(new FastRecheckChatService(users));
                    })
                    .Configure(app =>
                    {
                        app.UseRouting();
                        app.UseEndpoints(endpoints => endpoints.MapGrpcService<ChatService>());
                    }))
                .StartAsync();
            var addresses = host.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>();
            using var channel = GrpcChannel.ForAddress(addresses.Addresses.Single());
            TimeSpan timeout = TimeSpan.FromSeconds(5);

            using var b = Connect(sessionB);
            await b.RequestStream.WriteAsync(new ClientMessage { PlayerName = "B" });
            await b.RequestStream.WriteAsync(General("ready"));
            Assert.True(await b.ResponseStream.MoveNext().WaitAsync(timeout));
            Assert.Equal("ready", b.ResponseStream.Current.Chat.Text);

            using var a = Connect(sessionA);
            await a.RequestStream.WriteAsync(new ClientMessage { PlayerName = "A" });
            await a.RequestStream.WriteAsync(General("one"));
            Assert.True(await a.ResponseStream.MoveNext().WaitAsync(timeout));
            Assert.True(await b.ResponseStream.MoveNext().WaitAsync(timeout));
            Assert.Equal("one", b.ResponseStream.Current.Chat.Text);

            if (newCharacterName == null)
                Assert.True(sessions.TryRemove(sessionA, out _));
            else
                sessions[sessionA] = new GetUserSession { SelectedCharacterName = newCharacterName, UserGuid = userA };

            // A leaves its request stream open and sends no frame to trigger revalidation.
            RpcException ex = await Assert.ThrowsAsync<RpcException>(() => a.ResponseStream.MoveNext().WaitAsync(timeout));
            Assert.Equal(StatusCode.Unauthenticated, ex.StatusCode);
            log.AssertSingle("chat", "invalid_session", "/Chat.ChatApp/Chat", expectedCause);
            var sendError = await Record.ExceptionAsync(() => a.RequestStream.WriteAsync(General("two")).WaitAsync(timeout));
            Assert.True(sendError is InvalidOperationException or RpcException, $"Unexpected write result: {sendError}");

            // B can still use chat, and its next message confirms that A's second message never arrived.
            await b.RequestStream.WriteAsync(General("still connected"));
            Assert.True(await b.ResponseStream.MoveNext().WaitAsync(timeout));
            Assert.Equal("still connected", b.ResponseStream.Current.Chat.Text);

            AsyncDuplexStreamingCall<ClientMessage, ServerMessage> Connect(Guid session) =>
                channel.CreateCallInvoker().AsyncDuplexStreamingCall(new Method<ClientMessage, ServerMessage>(
                    MethodType.DuplexStreaming, "Chat.ChatApp", "Chat",
                    Marshallers.Create(m => m.ToByteArray(), ClientMessage.Parser.ParseFrom),
                    Marshallers.Create(m => m.ToByteArray(), ServerMessage.Parser.ParseFrom)),
                    null, new CallOptions(new Metadata
                    {
                        { GrpcSessionAuth.CustomerGuidHeader, customer.ToString() },
                        { GrpcSessionAuth.UserSessionGuidHeader, session.ToString() }
                    }));

            static ClientMessage General(string text) => new()
            {
                MesssageType = ChatType.MessageTypeGeneral,
                Chat = new ClientMessageChat { Text = text }
            };
        }

        private sealed class FastRecheckChatService : ChatService
        {
            public FastRecheckChatService(IUsersRepository users) : base(users, ChatBanTests.NoSanctions(), new ChatLogWriter(null), null) { }
            protected override TimeSpan SessionRecheckInterval => TimeSpan.FromMilliseconds(25);
        }

        [Theory]
        [InlineData(260)] // Unreal narrows message_type to uint8: 260 would show as 4, Whisper
        [InlineData(-1)]
        [InlineData(5)]
        public async Task UndeclaredChatType_IsDroppedWithANoticeToTheSender(int rawType)
        {
            await using var chat = new ChatHarness();
            var a = await chat.Connect("A");
            var b = await chat.Connect("B");
            await a.Send((ChatType)rawType, "spoofed channel", "B");
            await chat.Finish();

            Assert.Empty(b.Written);
            var notice = Assert.Single(a.Written);
            Assert.Equal("[Server]", notice.PlayerName);
            Assert.Equal(ChatType.MessageTypeGeneral, notice.MessageType);
            Assert.Contains("Unknown chat channel", notice.Chat.Text);
        }

        private sealed class ChatHarness : IAsyncDisposable
        {
            public Guid Customer { get; } = Guid.NewGuid();
            public MembershipRepository Membership { get; } = new();
            public ISanctionsRepository Sanctions { get; set; } = ChatBanTests.NoSanctions();
            private readonly List<Connection> _connections = new();
            private readonly IUsersRepository _users = DispatchProxy.Create<IUsersRepository, SessionRepository>();
            public SessionRepository Sessions => (SessionRepository)(object)_users;

            public async Task<Connection> Connect(string name, Guid? customer = null, Guid? user = null, string peer = null,
                CancellationToken call = default)
            {
                var connection = Start(name, customer, user, peer: peer, call: call);
                await connection.Identified.WaitAsync(TimeSpan.FromSeconds(5));
                return connection;
            }

            /// <summary>
            /// Connects once a stalled lookup the test has just let finish gives its slot back, which happens on
            /// another thread shortly after.
            /// </summary>
            public async Task<Connection> ConnectOnceALookupSlotIsFree(string name, string peer = null)
            {
                var deadline = DateTime.UtcNow.AddSeconds(5);
                while (true)
                {
                    var connection = Start(name, peer: peer);
                    await Task.WhenAny(connection.Identified, connection.Running).WaitAsync(TimeSpan.FromSeconds(5));
                    if (connection.Running.Exception?.InnerException is not RpcException { StatusCode: StatusCode.ResourceExhausted })
                        return connection;
                    Assert.True(DateTime.UtcNow < deadline, "The finished lookup kept its slot.");
                    connection.ExpectedFailure = true;
                    await Task.Delay(20);
                }
            }

            public Connection Start(string name, Guid? customer = null, Guid? user = null, bool firstFrame = true,
                Task<GetUserSession> lookup = null, string peer = null, CancellationToken call = default)
            {
                Guid session = Guid.NewGuid();
                var sessions = Sessions;
                sessions.Sessions[session] = new GetUserSession { SelectedCharacterName = name, UserGuid = user ?? Guid.NewGuid() };
                if (lookup != null) sessions.Pending[session] = lookup;
                var connection = new Connection();
                _connections.Add(connection);
                if (firstFrame)
                {
                    connection.Identified = connection.Queue(new ClientMessage
                    {
                        PlayerName = GrpcSessionAuth.IsRequired ? "Spoofed" : name
                    });
                }
                connection.Running = new ChatService(_users, Sanctions, new ChatLogWriter(null), Membership)
                    .Chat(connection, connection, new CallContext(customer ?? Customer, session, peer ?? "ipv4:127.0.0.1:1", call));
                return connection;
            }

            public async Task Finish()
            {
                foreach (var connection in _connections)
                    connection.Complete();
                await Task.WhenAll(_connections.Select(c => c.ExpectedFailure
                    ? c.Running.ContinueWith(_ => { }) : c.Running)).WaitAsync(TimeSpan.FromSeconds(10));
            }

            public async ValueTask DisposeAsync() => await Finish();
        }

        private sealed class MembershipRepository : IChatMembershipRepository
        {
            private readonly Dictionary<(ChatType, Guid, string), string[]> _members = new();
            private int _running;
            public bool Failure { get; set; }
            /// <summary>When set, lookups answer only once this completes, whatever their cancellation token says.</summary>
            public Task Stall { get; set; } = Task.CompletedTask;
            /// <summary>Completes with the first lookup's cancellation token when that lookup starts.</summary>
            public TaskCompletionSource<CancellationToken> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public int Running => Volatile.Read(ref _running);
            public void Set(ChatType type, Guid customer, string sender, params string[] members) => _members[(type, customer, sender)] = members;
            public Task<IEnumerable<string>> GetPartyMembers(Guid customerGUID, string characterName, CancellationToken cancellationToken) => Get(ChatType.MessageTypeParty, customerGUID, characterName, cancellationToken);
            public Task<IEnumerable<string>> GetGuildMembers(Guid customerGUID, string characterName, CancellationToken cancellationToken) => Get(ChatType.MessageTypeGuild, customerGUID, characterName, cancellationToken);
            private async Task<IEnumerable<string>> Get(ChatType type, Guid customer, string name, CancellationToken cancellationToken)
            {
                if (Failure) throw new InvalidOperationException("database unavailable");
                Interlocked.Increment(ref _running);
                Started.TrySetResult(cancellationToken);
                try
                {
                    await Stall;
                }
                finally
                {
                    Interlocked.Decrement(ref _running);
                }
                return _members.GetValueOrDefault((type, customer, name), Array.Empty<string>());
            }
        }

        public class SessionRepository : DispatchProxy
        {
            public ConcurrentDictionary<Guid, GetUserSession> Sessions { get; } = new();
            /// <summary>Sessions whose lookup answers only when the test completes the task.</summary>
            public ConcurrentDictionary<Guid, Task<GetUserSession>> Pending { get; } = new();
            /// <summary>The cancellation token handed to each stalled lookup.</summary>
            public ConcurrentQueue<CancellationToken> LookupTokens { get; } = new();
            protected override object Invoke(MethodInfo method, object[] args)
            {
                if (method.Name != nameof(IUsersRepository.GetUserSession))
                    throw new NotSupportedException(method.Name);
                if (Pending.TryGetValue((Guid)args[1], out var pending))
                {
                    LookupTokens.Enqueue((CancellationToken)args[2]);
                    return pending;
                }
                return Task.FromResult(Sessions.GetValueOrDefault((Guid)args[1]));
            }
        }

        // Acknowledge each frame on the next MoveNext, after Chat has processed it. Completing all
        // streams then drains every outbox, so absence assertions need no sleeps or timing guesses.
        internal sealed class Connection : IAsyncStreamReader<ClientMessage>, IServerStreamWriter<ServerMessage>
        {
            private readonly Channel<(ClientMessage Message, TaskCompletionSource Processed)> _input = Channel.CreateUnbounded<(ClientMessage, TaskCompletionSource)>();
            private TaskCompletionSource _processed;
            public List<ServerMessage> Written { get; } = new();
            public Task Running { get; set; } = Task.CompletedTask;
            public bool ExpectedFailure { get; set; }
            public Task Identified { get; set; } = Task.CompletedTask;
            public bool BlockWrites { get; set; }
            public TaskCompletionSource WriteStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public ClientMessage Current { get; private set; }
            public WriteOptions WriteOptions { get; set; }
            public Task Queue(ClientMessage message)
            {
                var processed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _input.Writer.TryWrite((message, processed));
                return processed.Task;
            }
            public Task Send(ChatType type, string text, string recipient = "") => Queue(new ClientMessage
            {
                PlayerName = "Spoofed", MesssageType = type, Chat = new ClientMessageChat { Text = text, RecipientName = recipient }
            }).WaitAsync(TimeSpan.FromSeconds(5));
            public void Complete() => _input.Writer.TryComplete();
            public async Task<bool> MoveNext(CancellationToken cancellationToken)
            {
                _processed?.TrySetResult();
                if (!await _input.Reader.WaitToReadAsync(cancellationToken)) return false;
                var item = await _input.Reader.ReadAsync(cancellationToken);
                Current = item.Message;
                _processed = item.Processed;
                return true;
            }
            public Task WriteAsync(ServerMessage message)
            {
                if (BlockWrites)
                {
                    // A transport that never drains: the write never completes.
                    WriteStarted.TrySetResult();
                    return new TaskCompletionSource().Task;
                }
                Written.Add(message);
                return Task.CompletedTask;
            }
        }

        internal sealed class CallContext : ServerCallContext
        {
            private readonly Metadata _headers = new();
            private readonly string _peer;
            private readonly CancellationToken _cancellation;
            public CallContext(Guid customer, Guid session, string peer = "ipv4:127.0.0.1:1", CancellationToken cancellation = default)
            {
                _peer = peer;
                _cancellation = cancellation;
                _headers.Add(GrpcSessionAuth.CustomerGuidHeader, customer.ToString());
                _headers.Add(GrpcSessionAuth.UserSessionGuidHeader, session.ToString());
            }
            protected override string MethodCore => "/Chat.ChatApp/Chat";
            protected override string HostCore => "localhost";
            protected override string PeerCore => _peer;
            protected override DateTime DeadlineCore => DateTime.MaxValue;
            protected override Metadata RequestHeadersCore => _headers;
            protected override CancellationToken CancellationTokenCore => _cancellation;
            protected override Metadata ResponseTrailersCore { get; } = new();
            protected override Status StatusCore { get; set; }
            protected override WriteOptions WriteOptionsCore { get; set; }
            protected override AuthContext AuthContextCore => null;
            protected override ContextPropagationToken CreatePropagationTokenCore(ContextPropagationOptions options) => throw new NotSupportedException();
            protected override Task WriteResponseHeadersAsyncCore(Metadata responseHeaders) => Task.CompletedTask;
        }
    }
}
