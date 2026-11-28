using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Grpc.Core;
using GuildServiceApp.Protos;
using OWSData.Models.StoredProcs;
using OWSData.Repositories.Interfaces;
using OWSGuild.Service;
using OWSShared.Grpc;
using OWSShared.Implementations;
using OWSShared.Options;

namespace OWSTests.Guild
{
    /// <summary>Doubles shared by the guild storage tests.</summary>
    internal static class GuildStorageTestDoubles
    {
        /// <summary>A live session whose selected character GetUserSession resolved to <paramref name="characterID"/>.</summary>
        public static GetUserSession Session(string characterName, int characterID, Guid? userGuid = null) =>
            new GetUserSession
            {
                UserGuid = userGuid ?? Guid.NewGuid(),
                SelectedCharacterName = characterName,
                CharName = characterID > 0 ? characterName : null,
                CharacterID = characterID
            };

        /// <param name="requireExpectedRevision">OWSGuild's OWSEconomyConfig:RequireExpectedRevision; storage is closed without it.</param>
        public static GuildService CreateService(IGuildStorageRepository storage, GetUserSession session, bool requireExpectedRevision = true,
            ICharactersRepository characters = null)
        {
            var users = DispatchProxy.Create<IUsersRepository, SessionStub>();
            ((SessionStub)(object)users).Session = session;
            return CreateService(storage, users, requireExpectedRevision, characters);
        }

        public static GuildService CreateService(IGuildStorageRepository storage, IUsersRepository users, bool requireExpectedRevision = true,
            ICharactersRepository characters = null) =>
            new GuildService(characters ?? DispatchProxy.Create<ICharactersRepository, Unused>(), users, new HeaderCustomerGUID(), storage,
                Microsoft.Extensions.Options.Options.Create(new EconomyOptions { RequireExpectedRevision = requireExpectedRevision }));

        public static GuildToSend StorageMessage(Guid customer, Guid guildGuid, bool deposit, string itemId, int quantity,
            params string[] claimedMembers)
        {
            var message = new GuildToSend
            {
                CustomerGuid = customer.ToString(),
                GuildAction = deposit ? GuildAction.MessageTypeStorageDeposit : GuildAction.MessageTypeStorageWithdraw,
                GuildInfo = new GuildInfo { GuildGuid = guildGuid.ToString("N") },
                GuildBank = new GuildStorage()
            };
            message.GuildBank.GuildStorageItems.Add(new GuildStorageItem { GuildItemId = itemId, GuildItemQuantity = quantity, GuildItemCustomData = "" });
            foreach (string name in claimedMembers)
            {
                message.GuildMembers.Add(new GuildMemberInfo { CharName = name });
            }
            return message;
        }

        /// <summary>
        /// Adds an open guild stream for <paramref name="characterID"/>, with its writer loop running as RegisterGuild runs
        /// it. Dispose to close it and remove it from the registry.
        /// </summary>
        public static RegisteredStream Register(Guid customer, int characterID, string userName = null)
        {
            var stream = new RegisteredStream(new ClientInfo
            {
                Id = Guid.NewGuid().ToString(),
                UserName = userName ?? $"char-{characterID}",
                CustomerGuid = customer,
                CharacterID = characterID
            });
            GuildService.Clients.Add(stream.Client);
            stream.Start();
            return stream;
        }

        /// <summary>
        /// A guild stream that records what reached it. <see cref="Delivered"/> queues a marker behind everything already
        /// queued and waits for it, so what it returns is everything queued before the call, with no sleeps.
        /// </summary>
        public sealed class RegisteredStream : IServerStreamWriter<GuildToSend>, IDisposable
        {
            private const string MarkerPrefix = "test-marker:";

            private readonly List<GuildToSend> _written = new List<GuildToSend>();
            private readonly CancellationTokenSource _closed = new CancellationTokenSource();
            private int _inFlight;
            private Task _run = Task.CompletedTask;

            public RegisteredStream(ClientInfo client)
            {
                Client = client;
                client.serverStreamWriter = this;
            }

            public ClientInfo Client { get; }
            public WriteOptions WriteOptions { get; set; }

            /// <summary>Runs before each write is recorded; throw to make the write fail, delay to keep it in flight.</summary>
            public Func<GuildToSend, Task> BeforeWrite { get; set; }

            /// <summary>How many times a write began while another was still in flight on this stream.</summary>
            public int OverlappingWrites;

            /// <summary>The writer loop; finished once the stream is closed or a write failed.</summary>
            public Task Run => _run;

            internal void Start() => _run = Task.Run(() => Client.RunAsync(_closed.Token));

            public async Task WriteAsync(GuildToSend message)
            {
                if (Interlocked.Increment(ref _inFlight) > 1)
                {
                    Interlocked.Increment(ref OverlappingWrites);
                }

                try
                {
                    if (BeforeWrite != null && !IsMarker(message))
                    {
                        await BeforeWrite(message);
                    }

                    lock (_written)
                    {
                        _written.Add(message.Clone());
                    }
                }
                finally
                {
                    Interlocked.Decrement(ref _inFlight);
                }
            }

            /// <summary>Everything written so far, waiting first for whatever is already queued.</summary>
            public async Task<List<GuildToSend>> Delivered()
            {
                string marker = MarkerPrefix + Guid.NewGuid().ToString("N");
                if (Client.Enqueue(new GuildToSend { GuildError = marker }))
                {
                    var deadline = DateTime.UtcNow.AddSeconds(30);
                    while (!Contains(marker))
                    {
                        if (_run.IsCompleted || DateTime.UtcNow > deadline)
                        {
                            break;
                        }
                        await Task.Delay(5);
                    }
                }

                lock (_written)
                {
                    return _written.Where(m => !IsMarker(m)).ToList();
                }
            }

            private bool Contains(string marker)
            {
                lock (_written)
                {
                    return _written.Any(m => m.GuildError == marker);
                }
            }

            private static bool IsMarker(GuildToSend message) => message.GuildError?.StartsWith(MarkerPrefix, StringComparison.Ordinal) == true;

            public void Dispose()
            {
                _closed.Cancel();
                GuildService.Clients.Remove(Client);
            }
        }

        public class SessionStub : DispatchProxy
        {
            public GetUserSession Session { get; set; }

            protected override object Invoke(MethodInfo targetMethod, object[] args)
            {
                if (targetMethod.Name == nameof(IUsersRepository.GetUserSession))
                {
                    return Task.FromResult(Session);
                }

                throw new NotSupportedException(targetMethod.Name);
            }
        }

        public class Unused : DispatchProxy
        {
            protected override object Invoke(MethodInfo targetMethod, object[] args) =>
                throw new NotSupportedException(targetMethod.Name);
        }

        public sealed class CallContext : ServerCallContext
        {
            private readonly Metadata _headers = new Metadata();
            private readonly CancellationToken _cancellationToken;

            public CallContext(Guid customerGuid, Guid? userSessionGuid = null, CancellationToken cancellationToken = default)
            {
                _headers.Add(GrpcSessionAuth.CustomerGuidHeader, customerGuid.ToString());
                _headers.Add(GrpcSessionAuth.UserSessionGuidHeader, (userSessionGuid ?? Guid.NewGuid()).ToString());
                _cancellationToken = cancellationToken;
            }

            protected override string MethodCore => "/guild.GuildApp/SendGuildMsg";
            protected override string HostCore => "localhost";
            protected override string PeerCore => "ipv4:127.0.0.1:1";
            protected override DateTime DeadlineCore => DateTime.MaxValue;
            protected override Metadata RequestHeadersCore => _headers;
            protected override CancellationToken CancellationTokenCore => _cancellationToken;
            protected override Metadata ResponseTrailersCore { get; } = new Metadata();
            protected override Status StatusCore { get; set; }
            protected override WriteOptions WriteOptionsCore { get; set; }
            protected override AuthContext AuthContextCore => null;

            protected override ContextPropagationToken CreatePropagationTokenCore(ContextPropagationOptions options) =>
                throw new NotSupportedException();

            protected override Task WriteResponseHeadersAsyncCore(Metadata responseHeaders) => Task.CompletedTask;
        }

        /// <summary>A RegisterGuild response stream: records writes and signals when one arrives.</summary>
        public sealed class RecordingStream : IServerStreamWriter<GuildToSend>
        {
            private readonly List<GuildToSend> _written = new List<GuildToSend>();
            private readonly SemaphoreSlim _arrived = new SemaphoreSlim(0);

            public WriteOptions WriteOptions { get; set; }

            public Task WriteAsync(GuildToSend message)
            {
                lock (_written)
                {
                    _written.Add(message.Clone());
                }
                _arrived.Release();
                return Task.CompletedTask;
            }

            /// <summary>Waits until at least <paramref name="count"/> messages were written, then returns them all.</summary>
            public async Task<List<GuildToSend>> WaitFor(int count)
            {
                for (int i = 0; i < count; i++)
                {
                    if (!await _arrived.WaitAsync(TimeSpan.FromSeconds(30)))
                    {
                        break;
                    }
                }

                lock (_written)
                {
                    return _written.ToList();
                }
            }
        }
    }
}
