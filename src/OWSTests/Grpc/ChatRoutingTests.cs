using System;
using System.Collections;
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

        [Fact]
        public async Task Whisper_ToANameNotOnline_TellsTheSenderInsteadOfEchoing()
        {
            await using var chat = new ChatHarness();
            var sender = await chat.Connect("A");
            var bystander = await chat.Connect("C");
            var otherTenant = await chat.Connect("B", Guid.NewGuid()); // same name, another customer: not the recipient

            await sender.Send(ChatType.MessageTypeWhisper, "private", " B ");
            await chat.Finish();

            var notice = Assert.Single(sender.Written);
            Assert.Equal("[Server]", notice.PlayerName);
            Assert.Equal(ChatType.MessageTypeWhisper, notice.MessageType);
            Assert.Equal("B", notice.RecipientName);
            Assert.Contains("not delivered: B is not online", notice.Chat.Text);
            Assert.Empty(bystander.Written);
            Assert.Empty(otherTenant.Written);
            var logged = Assert.Single(await chat.ReadLog());
            Assert.True(logged.Dropped);
            Assert.Equal("B", logged.TargetName);
            Assert.Equal("private", logged.Message);
        }

        [Fact]
        public async Task Whisper_IgnoresCase_AndNamesTheConnectedRecipient()
        {
            await using var chat = new ChatHarness();
            var sender = await chat.Connect("A");
            var recipient = await chat.Connect("B");

            await sender.Send(ChatType.MessageTypeWhisper, "private", "b");
            await chat.Finish();

            foreach (var written in new[] { sender.Written, recipient.Written })
            {
                var message = Assert.Single(written);
                Assert.Equal("A", message.PlayerName);
                Assert.Equal("B", message.RecipientName);
                Assert.Equal("private", message.Chat.Text);
            }
            var logged = Assert.Single(await chat.ReadLog());
            Assert.False(logged.Dropped);
            Assert.Equal("B", logged.TargetName);
        }

        [Fact]
        public async Task Whisper_WhenTheRecipientsStreamClosesDuringRouting_IsNotReportedAsSent()
        {
            await using var chat = new ChatHarness();
            var sender = await chat.Connect("A");
            var recipient = await chat.Connect("B");
            // What a send sees when it found B's stream just before the stream ended.
            CloseOutbox(recipient);

            await sender.Send(ChatType.MessageTypeWhisper, "private", "B");
            await chat.Finish();

            Assert.Empty(recipient.Written);
            var notice = Assert.Single(sender.Written);
            Assert.Equal("[Server]", notice.PlayerName);
            Assert.Equal("B", notice.RecipientName);
            Assert.True(Assert.Single(await chat.ReadLog()).Dropped);
        }

        [Fact]
        public async Task Whisper_SameTextToAnOfflineThenAnOnlineName_NamesEachRecipient()
        {
            await using var chat = new ChatHarness();
            var sender = await chat.Connect("A");
            var recipient = await chat.Connect("C");

            await sender.Send(ChatType.MessageTypeWhisper, "hello", "B");
            await sender.Send(ChatType.MessageTypeWhisper, "hello", "C");
            await chat.Finish();

            Assert.Equal(new[] { ("[Server]", "B"), ("A", "C") }, sender.Written.Select(m => (m.PlayerName, m.RecipientName)));
            Assert.Equal("C", Assert.Single(recipient.Written).RecipientName);
        }

        [Fact]
        public async Task Whisper_ToOneself_ArrivesOnce()
        {
            await using var chat = new ChatHarness();
            var sender = await chat.Connect("A");

            await sender.Send(ChatType.MessageTypeWhisper, "note", "a");
            await chat.Finish();

            var message = Assert.Single(sender.Written);
            Assert.Equal("A", message.PlayerName);
            Assert.Equal("A", message.RecipientName);
        }

        /// <summary>Completes a connected stream's outbox while ChatService still lists the stream.</summary>
        private static void CloseOutbox(Connection connection)
        {
            var clients = (IDictionary)typeof(ChatService).GetField("_clients", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null);
            object client = clients[connection];
            var outbox = (Channel<ServerMessage>)client.GetType().GetField("Outbox").GetValue(client);
            Assert.True(outbox.Writer.TryComplete());
        }

        [Fact]
        public async Task Whisper_NoticeForAHugeTypedName_FitsTheSendLimit()
        {
            await using var chat = new ChatHarness();
            var sender = await chat.Connect("A");
            string name = new string('x', ChatService.MaxReceiveMessageSize - 100); // about the most one frame can carry

            await sender.Send(ChatType.MessageTypeWhisper, "private", name);
            await chat.Finish();

            var notice = Assert.Single(sender.Written);
            Assert.Equal("[Server]", notice.PlayerName);
            Assert.True(notice.CalculateSize() < ChatService.MaxReceiveMessageSize + 1024);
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
            private readonly List<Connection> _connections = new();
            private readonly ChatLogRepository _logged = new();
            private readonly ChatLogWriter _log;
            private readonly IUsersRepository _users = DispatchProxy.Create<IUsersRepository, SessionRepository>();

            public ChatHarness() => _log = new ChatLogWriter(_logged);

            /// <summary>Writes out the queued chat log and returns it. Call once, after Finish.</summary>
            public async Task<List<ChatLogEntry>> ReadLog()
            {
                await _log.StartAsync(CancellationToken.None);
                await _log.StopAsync(CancellationToken.None);
                return _logged.Entries;
            }

            public async Task<Connection> Connect(string name, Guid? customer = null)
            {
                Guid session = Guid.NewGuid();
                ((SessionRepository)(object)_users).Sessions[session] = new GetUserSession { SelectedCharacterName = name, UserGuid = Guid.NewGuid() };
                var connection = new Connection();
                _connections.Add(connection);
                Task identified = connection.Queue(new ClientMessage
                {
                    PlayerName = GrpcSessionAuth.IsRequired ? "Spoofed" : name
                });
                connection.Running = new ChatService(_users, ChatBanTests.NoSanctions(), _log, Membership)
                    .Chat(connection, connection, new CallContext(customer ?? Customer, session));
                await identified.WaitAsync(TimeSpan.FromSeconds(5));
                return connection;
            }

            public async Task Finish()
            {
                foreach (var connection in _connections)
                    connection.Complete();
                await Task.WhenAll(_connections.Select(c => c.Running)).WaitAsync(TimeSpan.FromSeconds(10));
            }

            public async ValueTask DisposeAsync() => await Finish();
        }

        private sealed class ChatLogRepository : IChatLogRepository
        {
            public List<ChatLogEntry> Entries { get; } = new();
            public Task AddBatch(IReadOnlyCollection<ChatLogEntry> entries)
            {
                Entries.AddRange(entries);
                return Task.CompletedTask;
            }
            public Task<IEnumerable<ChatLogEntry>> Search(Guid customerGUID, string sender, string text, long beforeID, int limit) =>
                throw new NotSupportedException();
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
            protected override object Invoke(MethodInfo method, object[] args) => method.Name == nameof(IUsersRepository.GetUserSession)
                ? Task.FromResult(Sessions.GetValueOrDefault((Guid)args[1])) : throw new NotSupportedException(method.Name);
        }

        // Acknowledge each frame on the next MoveNext, after Chat has processed it. Completing all
        // streams then drains every outbox, so absence assertions need no sleeps or timing guesses.
        private sealed class Connection : IAsyncStreamReader<ClientMessage>, IServerStreamWriter<ServerMessage>
        {
            private readonly Channel<(ClientMessage Message, TaskCompletionSource Processed)> _input = Channel.CreateUnbounded<(ClientMessage, TaskCompletionSource)>();
            private TaskCompletionSource _processed;
            public List<ServerMessage> Written { get; } = new();
            public Task Running { get; set; } = Task.CompletedTask;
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
