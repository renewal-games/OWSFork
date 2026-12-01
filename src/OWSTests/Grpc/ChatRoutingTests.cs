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
using OWSData.Models.StoredProcs;
using OWSData.Models.Composites;
using OWSData.Repositories.Interfaces;
using OWSShared.Grpc;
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
        [InlineData("deleted")]
        [InlineData("ban")]
        [InlineData("character")]
        [InlineData("user")]
        [InlineData("expired")]
        public async Task Stream_RevalidatesIdleClients_AndStopsSendingAndReceiving(string change)
        {
            await using var chat = new ChatHarness(TimeSpan.FromMilliseconds(50));
            var a = await chat.Connect("A");
            var b = await chat.Connect("B");
            await a.Send(ChatType.MessageTypeGeneral, "before");
            await a.FirstWritten.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await b.FirstWritten.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var session = chat.Sessions.Sessions[a.SessionGuid];
            a.ExpectedStatus = StatusCode.Unauthenticated;
            switch (change)
            {
                case "deleted": chat.Sessions.Sessions.TryRemove(a.SessionGuid, out _); break;
                case "ban": chat.Sanctions.BannedUser = session.UserGuid; break;
                case "character": chat.Sessions.Sessions[a.SessionGuid] = new GetUserSession { UserGuid = session.UserGuid, SelectedCharacterName = "Other" }; break;
                case "user": chat.Sessions.Sessions[a.SessionGuid] = new GetUserSession { UserGuid = Guid.NewGuid(), SelectedCharacterName = "A" }; break;
                case "expired": chat.Sessions.Sessions[a.SessionGuid] = new GetUserSession { UserGuid = session.UserGuid, SelectedCharacterName = "A", ExpiresAt = DateTime.UtcNow.AddSeconds(-1) }; break;
            }
            var error = await Assert.ThrowsAsync<RpcException>(() => a.Running.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(StatusCode.Unauthenticated, error.StatusCode);
            // A queued frame after revocation cannot reach B; B's later broadcast cannot reach A.
            _ = a.Queue(new ClientMessage { Chat = new ClientMessageChat { Text = "after" } });
            await b.Send(ChatType.MessageTypeGeneral, "from B");
            await chat.Finish();
            Assert.Equal("before", Assert.Single(a.Written).Chat.Text);
            Assert.Equal(new[] { "before", "from B" }, b.Written.Select(m => m.Chat.Text));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Stream_ClosesRetryablyAfterRepeatedLookupFailures(bool sanctionsFail)
        {
            await using var chat = new ChatHarness(TimeSpan.FromMilliseconds(20));
            var a = await chat.Connect("A");
            // The session may still be valid, so the client must be told to reconnect rather than to log in again.
            a.ExpectedStatus = StatusCode.Unavailable;
            if (sanctionsFail) chat.Sanctions.Failure = true;
            else chat.Sessions.Failure = true;
            var error = await Assert.ThrowsAsync<RpcException>(() => a.Running.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(StatusCode.Unavailable, error.StatusCode);
            Assert.Equal(3, sanctionsFail ? chat.Sanctions.FailedLookups : chat.Sessions.FailedLookups);
        }

        [Fact]
        public async Task Stream_ClosesAtKnownExpiry_EvenWhenLookupsFail()
        {
            await using var chat = new ChatHarness();
            var a = await chat.Connect("A", expiresAt: DateTime.UtcNow.AddMilliseconds(200));
            a.ExpectedStatus = StatusCode.Unauthenticated;
            chat.Sessions.Failure = true;
            var error = await Assert.ThrowsAsync<RpcException>(() => a.Running.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(StatusCode.Unauthenticated, error.StatusCode);
            Assert.Equal(0, chat.Sessions.FailedLookups);
        }

        [Fact]
        public async Task Stream_ClosesAtKnownExpiry_WhileARevalidationLookupIsStillPending()
        {
            await using var chat = new ChatHarness(TimeSpan.FromMilliseconds(50));
            DateTime expiresAt = DateTime.UtcNow.AddMilliseconds(600);
            var a = await chat.Connect("A", expiresAt: expiresAt);
            var b = await chat.Connect("B");
            a.ExpectedStatus = StatusCode.Unauthenticated;
            // From now on A's session lookups hang, so the recheck that starts ~50 ms in is still pending at expiry.
            var held = new TaskCompletionSource<GetUserSession>(TaskCreationOptions.RunContinuationsAsynchronously);
            chat.Sessions.HoldFor = a.SessionGuid;
            chat.Sessions.Hold = held;
            await chat.Sessions.LookupHeld.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(DateTime.UtcNow < expiresAt);

            // Well inside the 5 s lookup timeout: the deadline, not the lookup, ends the stream.
            var error = await Assert.ThrowsAsync<RpcException>(() => a.Running.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.Equal(StatusCode.Unauthenticated, error.StatusCode);
            Assert.True(DateTime.UtcNow >= expiresAt);
            Assert.False(held.Task.IsCompleted);
            // The deadline was passed down to the repository, so the database work is cancelled too.
            await Settle(() => Volatile.Read(ref chat.Sessions.CancelledLookups) == 1);
            Assert.Equal(1, chat.Sessions.HeldLookups);
            Assert.Equal(1, chat.Sessions.CancelledLookups);

            _ = a.Queue(new ClientMessage { Chat = new ClientMessageChat { Text = "after" } });
            await b.Send(ChatType.MessageTypeGeneral, "from B");
            held.SetResult(null);
            await chat.Finish();
            Assert.Empty(a.Written);
            Assert.Equal("from B", Assert.Single(b.Written).Chat.Text);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Stream_CancelsTimedOutLookups_AndNeverStacksThem(bool lookupHonorsCancellation)
        {
            // As in production (30 s / 5 s), a lookup times out well before the next one is due.
            await using var chat = new ChatHarness(TimeSpan.FromMilliseconds(100), lookupTimeout: TimeSpan.FromMilliseconds(30));
            var a = await chat.Connect("A");
            a.ExpectedStatus = StatusCode.Unavailable;
            // From now on A's session lookups hang until cancelled (or, for a database slow to act on cancellation,
            // past it), standing in for a pool that has no free connection.
            var held = new TaskCompletionSource<GetUserSession>(TaskCreationOptions.RunContinuationsAsynchronously);
            chat.Sessions.HoldHonorsCancellation = lookupHonorsCancellation;
            chat.Sessions.HoldFor = a.SessionGuid;
            chat.Sessions.Hold = held;

            var error = await Assert.ThrowsAsync<RpcException>(() => a.Running.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(StatusCode.Unavailable, error.StatusCode);

            // Every lookup the stream started was cancelled through the repository's token. Cancellation callbacks
            // can still be running on the timer thread when the call ends, so let the counts settle first.
            int expectedOutstanding = lookupHonorsCancellation ? 0 : 1;
            await Settle(() => Volatile.Read(ref chat.Sessions.CancelledLookups) == Volatile.Read(ref chat.Sessions.HeldLookups) &&
                Volatile.Read(ref chat.Sessions.OutstandingLookups) == expectedOutstanding);
            Assert.Equal(chat.Sessions.HeldLookups, chat.Sessions.CancelledLookups);
            // Honoring cancellation, each timed-out lookup unwound before the next began and none outlives the
            // stream. Ignoring it, the one lookup that would not unwind blocked any further lookup for this stream.
            Assert.Equal(lookupHonorsCancellation ? 3 : 1, chat.Sessions.HeldLookups);
            Assert.Equal(expectedOutstanding, Volatile.Read(ref chat.Sessions.OutstandingLookups));
            held.SetResult(null);
        }

        private static async Task Settle(Func<bool> condition)
        {
            for (int i = 0; i < 200 && !condition(); i++)
                await Task.Delay(10);
        }

        [Theory]
        [InlineData("deleted")]
        [InlineData("character")]
        [InlineData("ban")]
        public async Task SessionInvalidatedWhileIdle_EndsTheCallAndStopsChat(string change)
        {
            var users = DispatchProxy.Create<IUsersRepository, SessionRepository>();
            var sessions = ((SessionRepository)(object)users).Sessions;
            var sanctions = DispatchProxy.Create<ISanctionsRepository, SanctionsRepository>();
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
                        services.AddSingleton(new ChatService(users, sanctions, new ChatLogWriter(null), null,
                            Microsoft.Extensions.Options.Options.Create(new ChatSessionOptions { RecheckInterval = TimeSpan.FromMilliseconds(25) })));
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

            switch (change)
            {
                case "deleted": Assert.True(sessions.TryRemove(sessionA, out _)); break;
                case "character": sessions[sessionA] = new GetUserSession { SelectedCharacterName = "Different character", UserGuid = userA }; break;
                case "ban": ((SanctionsRepository)(object)sanctions).BannedUser = userA; break;
            }

            // A leaves its request stream open and sends no frame to trigger revalidation.
            RpcException ex = await Assert.ThrowsAsync<RpcException>(() => a.ResponseStream.MoveNext().WaitAsync(timeout));
            Assert.Equal(StatusCode.Unauthenticated, ex.StatusCode);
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

        private sealed class ChatHarness : IAsyncDisposable
        {
            private readonly TimeSpan _interval;
            private readonly TimeSpan _lookupTimeout;
            public ChatHarness(TimeSpan? interval = null, TimeSpan? lookupTimeout = null)
            {
                _interval = interval ?? TimeSpan.FromSeconds(30);
                _lookupTimeout = lookupTimeout ?? TimeSpan.FromSeconds(5);
            }
            public Guid Customer { get; } = Guid.NewGuid();
            public MembershipRepository Membership { get; } = new();
            private readonly List<Connection> _connections = new();
            private readonly IUsersRepository _users = DispatchProxy.Create<IUsersRepository, SessionRepository>();
            public SessionRepository Sessions => (SessionRepository)(object)_users;
            private readonly ISanctionsRepository _sanctions = DispatchProxy.Create<ISanctionsRepository, SanctionsRepository>();
            public SanctionsRepository Sanctions => (SanctionsRepository)(object)_sanctions;

            public async Task<Connection> Connect(string name, Guid? customer = null, DateTime? expiresAt = null)
            {
                Guid session = Guid.NewGuid();
                ((SessionRepository)(object)_users).Sessions[session] = new GetUserSession { SelectedCharacterName = name, UserGuid = Guid.NewGuid(), ExpiresAt = expiresAt };
                var connection = new Connection { SessionGuid = session };
                _connections.Add(connection);
                Task identified = connection.Queue(new ClientMessage { PlayerName = "Spoofed" });
                connection.Running = new ChatService(_users, _sanctions, new ChatLogWriter(null), Membership,
                    Microsoft.Extensions.Options.Options.Create(new ChatSessionOptions { RecheckInterval = _interval, LookupTimeout = _lookupTimeout }))
                    .Chat(connection, connection, new CallContext(customer ?? Customer, session));
                await identified.WaitAsync(TimeSpan.FromSeconds(5));
                return connection;
            }

            public async Task Finish()
            {
                foreach (var connection in _connections)
                    connection.Complete();
                foreach (var connection in _connections)
                {
                    if (connection.ExpectedStatus is StatusCode expected)
                        Assert.Equal(expected, (await Assert.ThrowsAsync<RpcException>(() => connection.Running.WaitAsync(TimeSpan.FromSeconds(10)))).StatusCode);
                    else
                        await connection.Running.WaitAsync(TimeSpan.FromSeconds(10));
                }
            }

            public async ValueTask DisposeAsync() => await Finish();
        }

        private sealed class MembershipRepository : IChatMembershipRepository
        {
            private readonly Dictionary<(ChatType, Guid, string), string[]> _members = new();
            public bool Failure { get; set; }
            public void Set(ChatType type, Guid customer, string sender, params string[] members) => _members[(type, customer, sender)] = members;
            public Task<IEnumerable<string>> GetPartyMembers(Guid customerGUID, string characterName) => Get(ChatType.MessageTypeParty, customerGUID, characterName);
            public Task<IEnumerable<string>> GetGuildMembers(Guid customerGUID, string characterName) => Get(ChatType.MessageTypeGuild, customerGUID, characterName);
            private Task<IEnumerable<string>> Get(ChatType type, Guid customer, string name)
            {
                if (Failure) throw new InvalidOperationException("database unavailable");
                return Task.FromResult<IEnumerable<string>>(_members.GetValueOrDefault((type, customer, name), Array.Empty<string>()));
            }
        }

        public class SessionRepository : DispatchProxy
        {
            public ConcurrentDictionary<Guid, GetUserSession> Sessions { get; } = new();
            public volatile bool Failure;
            public int FailedLookups;
            // Lookups for HoldFor return Hold's task, which the test completes (or not) itself.
            public Guid HoldFor;
            public volatile TaskCompletionSource<GetUserSession> Hold;
            // Whether a held lookup ends when its token is cancelled, as Npgsql's does, or keeps running regardless.
            public volatile bool HoldHonorsCancellation;
            public int HeldLookups;
            public int CancelledLookups;
            public int OutstandingLookups;
            public TaskCompletionSource LookupHeld { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            protected override object Invoke(MethodInfo method, object[] args)
            {
                if (method.Name != nameof(IUsersRepository.GetUserSession)) throw new NotSupportedException(method.Name);
                if (Hold is { } hold && (Guid)args[1] == HoldFor)
                {
                    var cancellationToken = (CancellationToken)args[2];
                    Interlocked.Increment(ref HeldLookups);
                    Interlocked.Increment(ref OutstandingLookups);
                    cancellationToken.Register(() => Interlocked.Increment(ref CancelledLookups));
                    Task<GetUserSession> lookup = HoldHonorsCancellation ? hold.Task.WaitAsync(cancellationToken) : hold.Task;
                    // Counted down before the caller can observe the lookup's end.
                    lookup = lookup.ContinueWith(t =>
                    {
                        Interlocked.Decrement(ref OutstandingLookups);
                        return t;
                    }, TaskContinuationOptions.ExecuteSynchronously).Unwrap();
                    LookupHeld.TrySetResult();
                    return lookup;
                }
                if (Failure)
                {
                    Interlocked.Increment(ref FailedLookups);
                    throw new InvalidOperationException("database unavailable");
                }
                return Task.FromResult(Sessions.GetValueOrDefault((Guid)args[1]));
            }
        }

        public class SanctionsRepository : DispatchProxy
        {
            public Guid? BannedUser;
            public volatile bool Failure;
            public int FailedLookups;
            protected override object Invoke(MethodInfo method, object[] args)
            {
                if (method.Name != nameof(ISanctionsRepository.GetActive)) throw new NotSupportedException(method.Name);
                if (Failure)
                {
                    Interlocked.Increment(ref FailedLookups);
                    throw new InvalidOperationException("database unavailable");
                }
                return Task.FromResult(new ActiveSanctions { Ban = BannedUser == (Guid)args[1] ? new Sanction() : null });
            }
        }

        // Acknowledge each frame on the next MoveNext, after Chat has processed it. Completing all
        // streams then drains every outbox, so absence assertions need no sleeps or timing guesses.
        private sealed class Connection : IAsyncStreamReader<ClientMessage>, IServerStreamWriter<ServerMessage>
        {
            private readonly Channel<(ClientMessage Message, TaskCompletionSource Processed)> _input = Channel.CreateUnbounded<(ClientMessage, TaskCompletionSource)>();
            private TaskCompletionSource _processed;
            public List<ServerMessage> Written { get; } = new();
            public TaskCompletionSource FirstWritten { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public Task Running { get; set; } = Task.CompletedTask;
            public Guid SessionGuid { get; set; }
            public StatusCode? ExpectedStatus { get; set; }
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
                Written.Add(message);
                FirstWritten.TrySetResult();
                return Task.CompletedTask;
            }
        }

        private sealed class CallContext : ServerCallContext
        {
            private readonly Metadata _headers = new();
            public CallContext(Guid customer, Guid session)
            {
                _headers.Add(GrpcSessionAuth.CustomerGuidHeader, customer.ToString());
                _headers.Add(GrpcSessionAuth.UserSessionGuidHeader, session.ToString());
            }
            protected override string MethodCore => "/Chat.ChatApp/Chat";
            protected override string HostCore => "localhost";
            protected override string PeerCore => "ipv4:127.0.0.1:1";
            protected override DateTime DeadlineCore => DateTime.MaxValue;
            protected override Metadata RequestHeadersCore => _headers;
            protected override CancellationToken CancellationTokenCore => CancellationToken.None;
            protected override Metadata ResponseTrailersCore { get; } = new();
            protected override Status StatusCore { get; set; }
            protected override WriteOptions WriteOptionsCore { get; set; }
            protected override AuthContext AuthContextCore => null;
            protected override ContextPropagationToken CreatePropagationTokenCore(ContextPropagationOptions options) => throw new NotSupportedException();
            protected override Task WriteResponseHeadersAsyncCore(Metadata responseHeaders) => Task.CompletedTask;
        }
    }
}
