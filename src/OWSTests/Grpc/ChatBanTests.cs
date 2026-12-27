using System;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using ChatServiceApp.Protos;
using Grpc.Core;
using OWSChat.Service;
using OWSData.Models.Composites;
using OWSData.Models.StoredProcs;
using OWSData.Repositories.Implementations.Postgres;
using OWSData.Repositories.Interfaces;
using OWSShared.Grpc;
using OWSShared.Options;
using OWSTests.Database;
using OWSTests.Party;
using Xunit;

namespace OWSTests.Grpc
{
    /// <summary>
    /// A ban writes an AccountSanctions row and leaves the session alive, so chat has to read the ban itself: when a
    /// stream opens, and again with every session recheck.
    /// </summary>
    [Collection(SessionAuthEnvironmentCollection.Name)]
    public class ChatBanTests : IClassFixture<PostgresTestDatabases>, IDisposable
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

        private readonly PostgresTestDatabases _databases;
        private readonly string _previous = Environment.GetEnvironmentVariable(GrpcSessionAuth.RequireSessionAuthVariable);

        public ChatBanTests(PostgresTestDatabases databases)
        {
            _databases = databases;
            Environment.SetEnvironmentVariable(GrpcSessionAuth.RequireSessionAuthVariable, "true");
        }

        public void Dispose() => Environment.SetEnvironmentVariable(GrpcSessionAuth.RequireSessionAuthVariable, _previous);

        /// <summary>A sanctions repository in which no account has a ban or a mute.</summary>
        internal static ISanctionsRepository NoSanctions() => Sanctions(() => new ActiveSanctions());

        private static ISanctionsRepository Sanctions(Func<ActiveSanctions> read) =>
            FakeRepository.Create<ISanctionsRepository>((method, _) => method.Name == nameof(ISanctionsRepository.GetActive)
                ? Task.FromResult(read())
                : throw new NotSupportedException(method.Name));

        [Fact]
        public async Task BannedAccountWithALiveSession_IsRefusedAtAdmission()
        {
            using var log = new RejectionLog();
            var stream = new ChatStream(Sanctions(() => new ActiveSanctions { Ban = new Sanction { Kind = SanctionKinds.Ban } }));

            await stream.AssertClosedAsBanned(log);

            Assert.False(stream.Written.TryRead(out _));
        }

        [Fact]
        public async Task BanAddedWhileTheStreamIsIdle_ClosesItAtTheNextRecheck()
        {
            using var log = new RejectionLog();
            var active = new ActiveSanctions();
            var stream = new ChatStream(Sanctions(() => Volatile.Read(ref active)));
            await stream.AssertChatWorks("before the ban");

            Volatile.Write(ref active, new ActiveSanctions { Ban = new Sanction { Kind = SanctionKinds.Ban } });

            // The client sends nothing after the ban and keeps its request stream open.
            await stream.AssertClosedAsBanned(log);
        }

        [Fact]
        public async Task MutedAccount_KeepsItsStream()
        {
            var lookups = new Lookups();
            var stream = new ChatStream(Sanctions(() =>
            {
                lookups.Count();
                return new ActiveSanctions { Mute = new Sanction { Kind = SanctionKinds.Mute } };
            }));

            await lookups.WaitForMore(3);

            Assert.Equal("[Server]", (await stream.Say("muted")).PlayerName);
            await stream.Finish();
        }

        [Fact]
        public async Task FailedSanctionsRead_KeepsAnOpenStream_AndALaterRecheckStillFindsTheBan()
        {
            using var log = new RejectionLog();
            var lookups = new Lookups();
            Func<ActiveSanctions> read = () => new ActiveSanctions();
            var stream = new ChatStream(Sanctions(() => Volatile.Read(ref read)()));
            await stream.AssertChatWorks("before the outage");

            Volatile.Write(ref read, () =>
            {
                lookups.Count();
                throw new InvalidOperationException("database unavailable");
            });
            await lookups.WaitForMore(3);
            await stream.AssertChatWorks("during the outage");

            Volatile.Write(ref read, () => new ActiveSanctions { Ban = new Sanction { Kind = SanctionKinds.Ban } });
            await stream.AssertClosedAsBanned(log);
        }

        // Refused, but not as Unauthenticated: the game client stops reconnecting on that status.
        [Fact]
        public async Task FailedSanctionsReadAtAdmission_RefusesTheStreamWithoutRejectingTheSession()
        {
            using var log = new RejectionLog();
            var stream = new ChatStream(Sanctions(() => throw new InvalidOperationException("database unavailable")));

            await Assert.ThrowsAsync<InvalidOperationException>(() => stream.Running.WaitAsync(Timeout));

            Assert.Empty(log.Rejections);
        }

        // The real query decides what counts as an active ban. setup.sql alone has no AccountSanctions table.
        [PostgresFact]
        public async Task OnlyAnUnexpiredUnrevokedBan_RefusesTheStream()
        {
            var options = new StorageOptions { OWSDBConnectionString = _databases.ConnectionString(SchemaSource.Migrated) };
            var sanctions = new SanctionsRepository(Microsoft.Extensions.Options.Options.Create(options));
            Guid customer = Guid.NewGuid();
            Guid user = Guid.NewGuid();

            await Ban(DateTime.UtcNow.AddMinutes(-1));
            await AssertAdmitted();

            await Ban(DateTime.UtcNow.AddHours(1));
            using (var log = new RejectionLog())
                await new ChatStream(sanctions, customer, user).AssertClosedAsBanned(log);

            Assert.Equal(1, await sanctions.RevokeActive(customer, user, SanctionKinds.Ban, "staff"));
            await AssertAdmitted();

            Task Ban(DateTime expiresAtUtc) =>
                sanctions.Add(customer, user, SanctionKinds.Ban, "test", "A", expiresAtUtc, "staff", "console");

            async Task AssertAdmitted()
            {
                var stream = new ChatStream(sanctions, customer, user);
                await stream.AssertChatWorks("hello");
                await stream.Finish();
            }
        }

        private sealed class FastRecheckChatService : ChatService
        {
            public FastRecheckChatService(IUsersRepository users, ISanctionsRepository sanctions)
                : base(users, sanctions, new ChatLogWriter(null), null) { }

            protected override TimeSpan SessionRecheckInterval => TimeSpan.FromMilliseconds(25);
        }

        /// <summary>Counts sanctions reads, so a test can wait for rechecks instead of sleeping.</summary>
        private sealed class Lookups
        {
            private readonly SemaphoreSlim _seen = new(0);

            public void Count() => _seen.Release();

            public async Task WaitForMore(int count)
            {
                for (int i = 0; i < count; i++)
                    Assert.True(await _seen.WaitAsync(Timeout), "The stream stopped reading sanctions.");
            }
        }

        /// <summary>One chat call on a live session that never ends by itself.</summary>
        private sealed class ChatStream : IAsyncStreamReader<ClientMessage>, IServerStreamWriter<ServerMessage>
        {
            private readonly Channel<ClientMessage> _input = Channel.CreateUnbounded<ClientMessage>();
            private readonly Channel<ServerMessage> _output = Channel.CreateUnbounded<ServerMessage>();

            public ChatStream(ISanctionsRepository sanctions, Guid? customer = null, Guid? user = null)
            {
                var session = new GetUserSession { SelectedCharacterName = "A", UserGuid = user ?? Guid.NewGuid() };
                IUsersRepository users = FakeRepository.Create<IUsersRepository>((_, _) => Task.FromResult(session));
                var context = new TestServerCallContext { MethodName = "/Chat.ChatApp/Chat" };
                context.Headers.Add(GrpcSessionAuth.CustomerGuidHeader, (customer ?? Guid.NewGuid()).ToString());
                context.Headers.Add(GrpcSessionAuth.UserSessionGuidHeader, Guid.NewGuid().ToString());

                _input.Writer.TryWrite(new ClientMessage { PlayerName = "A" });
                Running = new FastRecheckChatService(users, sanctions).Chat(this, this, context);
            }

            public Task Running { get; }
            public ChannelReader<ServerMessage> Written => _output.Reader;
            public ClientMessage Current { get; private set; }
            public WriteOptions WriteOptions { get; set; }

            /// <summary>Sends a general chat line and returns the server's answer to it.</summary>
            public async Task<ServerMessage> Say(string text)
            {
                _input.Writer.TryWrite(new ClientMessage
                {
                    MesssageType = ChatType.MessageTypeGeneral,
                    Chat = new ClientMessageChat { Text = text }
                });
                return await _output.Reader.ReadAsync().AsTask().WaitAsync(Timeout);
            }

            public async Task AssertChatWorks(string text)
            {
                ServerMessage echo = await Say(text);
                Assert.Equal("A", echo.PlayerName);
                Assert.Equal(text, echo.Chat.Text);
            }

            public async Task AssertClosedAsBanned(RejectionLog log)
            {
                RpcException ex = await Assert.ThrowsAsync<RpcException>(() => Running.WaitAsync(Timeout));
                Assert.Equal(StatusCode.Unauthenticated, ex.StatusCode);
                log.AssertSingle("chat", "invalid_session", "/Chat.ChatApp/Chat", "banned");
            }

            public async Task Finish()
            {
                _input.Writer.TryComplete();
                await Running.WaitAsync(Timeout);
            }

            public async Task<bool> MoveNext(CancellationToken cancellationToken)
            {
                if (!await _input.Reader.WaitToReadAsync(cancellationToken))
                    return false;

                Current = await _input.Reader.ReadAsync(cancellationToken);
                return true;
            }

            public Task WriteAsync(ServerMessage message)
            {
                _output.Writer.TryWrite(message);
                return Task.CompletedTask;
            }
        }
    }
}
