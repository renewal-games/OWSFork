using Grpc.Core;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using OWSData.Models.Composites;
using OWSData.Models.StoredProcs;
using OWSData.Repositories.Interfaces;
using OWSShared.Interfaces;
using OWSShared.Grpc;
using Google.Protobuf.WellKnownTypes;
using GuildServiceApp.Protos;
using PartyServiceApp.Protos;
using OWSGuild.Requests.Guild;
using Google.Protobuf.Collections;

namespace OWSGuild.Service
{

    public class GuildService : GuildApp.GuildAppBase
    {
        /// <summary>Every open RegisterGuild stream. Each one is written only by its own RegisterGuild call.</summary>
        public static readonly GuildClientRegistry Clients = new GuildClientRegistry();

        // A registration that keeps being outrun by newer storage updates while it reads its first snapshot gives up
        // after this many reads; the updates it lost to already carry the newer storage.
        private const int InitialSnapshotAttempts = 5;

        private readonly ICharactersRepository _charactersRepository;
        private readonly IUsersRepository _usersRepository;
        private readonly IHeaderCustomerGUID _customerGuid;
        private readonly IGuildStorageRepository _guildStorageRepository;

        public GuildService(ICharactersRepository charactersRepository,
            IUsersRepository usersRepository,
            IHeaderCustomerGUID customerGuid,
            IGuildStorageRepository guildStorageRepository)
        {
            _charactersRepository = charactersRepository;
            _usersRepository = usersRepository;
            _customerGuid = customerGuid;
            _guildStorageRepository = guildStorageRepository;
        }

        public override async Task RegisterGuild(GuildRegister request, IServerStreamWriter<GuildToSend> responseStream, ServerCallContext context)
        {
            // Registration is bound to the session's character, so a client cannot register the stream as someone else.
            (Guid customerGuid, GetUserSession session) = await ResolveCaller(request.CustomerGuid, context, request.UserName);
            GuildStorageCaller storageCaller = StorageCaller(customerGuid, session);

            // With session auth on, the stream belongs to the character the session resolved (its exact stored name and
            // CharacterID), not to the name in the request. Without it nothing is verified: the stream keeps the request
            // name for the legacy guild messages and receives no storage.
            var client = new ClientInfo
            {
                Id = request.UserId,
                UserName = storageCaller != null ? session.CharName : request.UserName,
                CustomerGuid = customerGuid,
                CharacterID = storageCaller?.CharacterID ?? 0,
                serverStreamWriter = responseStream
            };

            // The stream speaks for the session that opened it, and only while that session lasts: logout, a replacement
            // login and expiry end the session, and a session that selects another character is no longer this one's.
            // Each message is checked against the session before it is written, and the stream ends at the expiry.
            using var sessionEnd = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
            if (session != null)
            {
                GrpcSessionAuth.TryReadCredentials(context, out _, out Guid userSessionGuid);
                client.SessionCheck = () => IsSameSession(customerGuid, userSessionGuid, session);
                if (session.ExpiresAt is DateTime expiresAt)
                {
                    TimeSpan left = expiresAt - DateTime.UtcNow;
                    sessionEnd.CancelAfter(left <= TimeSpan.Zero ? TimeSpan.Zero : left < MaxTimer ? left : MaxTimer);
                }
            }

            // Registered before the first snapshot is read, so a transfer that commits after that read still reaches it.
            Clients.Add(client);
            try
            {
                await QueueInitialGuildSettings(client, customerGuid, storageCaller);
                await client.RunAsync(sessionEnd.Token);
            }
            finally
            {
                Clients.Remove(client);
            }

            if (client.SessionEnded || (sessionEnd.IsCancellationRequested && !context.CancellationToken.IsCancellationRequested))
            {
                throw new RpcException(new Status(StatusCode.Unauthenticated, "The guild stream's session ended. Sign in and register again."));
            }
        }

        // CancellationTokenSource.CancelAfter takes at most uint.MaxValue - 1 milliseconds; a later expiry is left to the
        // per-message check until then.
        private static readonly TimeSpan MaxTimer = TimeSpan.FromMilliseconds(uint.MaxValue - 1);

        /// <summary>
        /// Whether the session a stream registered with still resolves to the same user and character. False once it is
        /// gone (logout, replacement login), expired, or has selected another character.
        /// </summary>
        private async Task<bool> IsSameSession(Guid customerGuid, Guid userSessionGuid, GetUserSession registered)
        {
            GetUserSession current = await _usersRepository.GetUserSession(customerGuid, userSessionGuid);
            return current != null
                && current.UserGuid.HasValue
                && current.UserGuid == registered.UserGuid
                && current.CharacterID == registered.CharacterID
                && string.Equals(current.SelectedCharacterName, registered.SelectedCharacterName, StringComparison.Ordinal)
                && (current.ExpiresAt == null || current.ExpiresAt > DateTime.UtcNow);
        }

        private async Task QueueInitialGuildSettings(ClientInfo client, Guid customerGuid, GuildStorageCaller storageCaller)
        {
            _customerGuid.CustomerGUID = customerGuid;
            GuildToSend legacy;
            try
            {
                GetInitialGuildSettingsRequest getInitalGuildSettings = new GetInitialGuildSettingsRequest();
                getInitalGuildSettings.SetData(_charactersRepository, _customerGuid, client.UserName);
                legacy = await getInitalGuildSettings.Handle();
            }
            catch
            {
                legacy = null;
            }
            legacy ??= new GuildToSend();

            if (storageCaller == null)
            {
                if (legacy.GuildMembers.Count != 0)
                {
                    client.Enqueue(legacy);
                }
                return;
            }

            // The settings, members and abilities above come from routines the Postgres schema does not define, so on
            // Postgres that read fails and carries only an error. Guild, members and storage come from a query of their
            // own, checked against the session's character, so a member still receives the persisted storage.
            for (int attempt = 1; ; attempt++)
            {
                GuildStorageSnapshot snapshot = await _guildStorageRepository.GetSnapshotForCharacter(storageCaller);
                if (snapshot == null)
                {
                    if (legacy.GuildMembers.Count != 0)
                    {
                        client.Enqueue(legacy);
                    }
                    return;
                }

                GuildToSend initial = legacy.Clone();
                initial.CustomerGuid = customerGuid.ToString();
                initial.GuildAction = GuildAction.MessageTypeInitial;
                initial.GuildInfo ??= new GuildInfo();
                if (string.IsNullOrEmpty(initial.GuildInfo.GuildGuid))
                {
                    initial.GuildInfo.GuildGuid = snapshot.GuildGuid.ToString("N");
                }
                if (initial.GuildMembers.Count == 0)
                {
                    initial.GuildMembers.Add(ToProto(snapshot.Members));
                }
                // The failed legacy read leaves LoadGuildFailedMessage here, but the guild did load, from the query above.
                initial.GuildError = "";
                initial.GuildBank = new GuildStorage { GuildStorageVersion = snapshot.StorageVersion };
                initial.GuildBank.GuildCurrentStoredItems.Add(ToProto(snapshot.StoredItems));

                // A transfer that committed after this read may already have queued a newer snapshot; then read again so
                // this one does not take the stream back to older storage.
                if (client.EnqueueStorage(initial, snapshot.GuildGuid, snapshot.StorageVersion, allowSameVersion: true) != StorageEnqueue.Outdated
                    || attempt == InitialSnapshotAttempts)
                {
                    return;
                }
            }
        }


        public override async Task<Empty> SendGuildMsg(GuildToSend request, ServerCallContext context)
        {
            GuildToSend GuildInformation = null;
            (Guid customerGuid, GetUserSession session) = await ResolveCaller(request.CustomerGuid, context, null);
            _customerGuid.CustomerGUID = customerGuid;
            switch (request.GuildAction)
            {
                case GuildAction.MessageTypeAsk:
                    Publish(customerGuid, new[] { request.GuildMembers[1].CharName }, request);
                    break;
                case GuildAction.MessageTypeCreate:
                case GuildAction.MessageTypeAdd:

                    CreateGuildOrAddMemberRequest createGuildOrAddMemberRequest = new CreateGuildOrAddMemberRequest();
                    createGuildOrAddMemberRequest.SetData(_charactersRepository, _customerGuid, request);

                    GuildInformation = await createGuildOrAddMemberRequest.Handle();

                    PublishToMembers(customerGuid, GuildInformation);
                    break;
                case GuildAction.MessageTypeAbility:
                    AddGuildAbilitiesRequest addGuildAbilities = new AddGuildAbilitiesRequest();
                    addGuildAbilities.SetData(_charactersRepository, _customerGuid, request);

                    GuildInformation = await addGuildAbilities.Handle();

                    PublishToMembers(customerGuid, GuildInformation);
                    break;
                case GuildAction.MessageTypeStorageDeposit:
                case GuildAction.MessageTypeStorageWithdraw:
                    await TransferStorage(request, customerGuid, StorageCaller(customerGuid, session));
                    break;
            }
            return new Empty();
        }

        /// <summary>
        /// Deposit or withdraw for the session's own character (code issue #188). The request only names the guild and
        /// the stacks to move: the character is the session's (by CharacterID and user), the guild must be its own, every
        /// quantity must be positive, and the items move between the character's bag and the persisted guild storage in
        /// one transaction, so a deposit has to come out of the bag and a withdrawal can never exceed the stored balance.
        /// The update is queued for the guild's members as the database lists them; request.GuildMembers is ignored.
        /// Once the transaction commits the call succeeds: delivery happens on each member's own stream and cannot fail
        /// it. The request names its transfer with guild_storage_transfer_id, and the receipt commits with the transfer, so
        /// a retry after a lost response or a passed deadline returns success without moving the items again.
        /// The character must not be in the world: a zone server holding it would save its in-memory bag over the transfer
        /// (the repository refuses with "in_world" and fences off any older copy).
        /// </summary>
        private async Task TransferStorage(GuildToSend request, Guid customerGuid, GuildStorageCaller caller)
        {
            // With session auth off, or a session whose selected character is not one of its user's, there is no trusted
            // character to debit or credit.
            if (caller == null)
            {
                throw new RpcException(new Status(StatusCode.Unauthenticated, "Sign in with a selected character to use guild storage."));
            }

            if (request.GuildInfo == null || !Guid.TryParse(request.GuildInfo.GuildGuid, out Guid guildGuid) || guildGuid == Guid.Empty)
            {
                throw new RpcException(new Status(StatusCode.InvalidArgument, "A valid guild_guid is required."));
            }

            if (request.GuildBank == null || request.GuildBank.GuildStorageItems.Count == 0)
            {
                throw new RpcException(new Status(StatusCode.InvalidArgument, "No guild storage items to move."));
            }

            if (!Guid.TryParse(request.GuildBank.GuildStorageTransferId, out Guid transferID) || transferID == Guid.Empty)
            {
                throw new RpcException(new Status(StatusCode.InvalidArgument,
                    "A guild_storage_transfer_id is required: a fresh UUID per transfer, sent again only to retry it."));
            }

            var items = new List<GuildStorageTransferItem>();
            foreach (GuildStorageItem item in request.GuildBank.GuildStorageItems)
            {
                if (item.GuildItemQuantity <= 0)
                {
                    throw new RpcException(new Status(StatusCode.InvalidArgument, "guild_item_quantity must be positive."));
                }

                if (string.IsNullOrWhiteSpace(item.GuildItemId))
                {
                    throw new RpcException(new Status(StatusCode.InvalidArgument, "guild_item_id is required."));
                }

                items.Add(new GuildStorageTransferItem
                {
                    ItemIDTag = item.GuildItemId,
                    Quantity = item.GuildItemQuantity,
                    CustomData = item.GuildItemCustomData ?? ""
                });
            }

            bool deposit = request.GuildAction == GuildAction.MessageTypeStorageDeposit;
            GuildStorageTransferResult result = await _guildStorageRepository.Transfer(caller, transferID, guildGuid, deposit, items);
            if (!result.Success)
            {
                throw new RpcException(result.ReasonCode switch
                {
                    "not_owner" => new Status(StatusCode.PermissionDenied, "That character is not yours."),
                    "not_member" => new Status(StatusCode.PermissionDenied, "Your character is not a member of this guild."),
                    "bad_request" => new Status(StatusCode.InvalidArgument, "Invalid guild storage request."),
                    "transfer_id_reused" => new Status(StatusCode.AlreadyExists,
                        "That guild_storage_transfer_id was already used for a different transfer or character."),
                    "in_world" => new Status(StatusCode.FailedPrecondition,
                        "Guild storage is not available while your character is in the world."),
                    "first_login_pending" => new Status(StatusCode.FailedPrecondition,
                        "Enter the world once with this character before using guild storage."),
                    "insufficient_items" => new Status(StatusCode.FailedPrecondition, "Your inventory does not hold those items."),
                    "item_locked" => new Status(StatusCode.FailedPrecondition, "Those items are locked. Unlock them first."),
                    "insufficient_storage" => new Status(StatusCode.FailedPrecondition, "Guild storage does not hold those items."),
                    "storage_full" => new Status(StatusCode.FailedPrecondition, "Guild storage cannot hold that many."),
                    "inventory_full" => new Status(StatusCode.FailedPrecondition,
                        "Your inventory has no room for those items. Keep one slot free for each item you have equipped."),
                    "bag_displaced" => new Status(StatusCode.FailedPrecondition,
                        "Your inventory has items outside its slots. Enter the world once to sort them, then withdraw again."),
                    "no_inventory" => new Status(StatusCode.FailedPrecondition, "Your character has no inventory."),
                    "multiple_inventories" => new Status(StatusCode.FailedPrecondition,
                        "Your character has more than one inventory, which guild storage does not support."),
                    _ => new Status(StatusCode.Internal, "Guild storage transfer failed.")
                });
            }

            // A retry of a committed transfer: the first attempt already queued its update.
            if (result.Replayed)
            {
                return;
            }

            GuildStorageSnapshot snapshot = result.Snapshot;
            var update = new GuildToSend
            {
                CustomerGuid = customerGuid.ToString(),
                GuildAction = request.GuildAction,
                // Same dash-less form GetInitialGuildSettings sends.
                GuildInfo = new GuildInfo { GuildGuid = guildGuid.ToString("N") },
                GuildBank = new GuildStorage { GuildStorageVersion = snapshot.StorageVersion }
            };
            update.GuildBank.GuildStorageItems.Add(items.Select(i => new GuildStorageItem
            {
                GuildItemId = i.ItemIDTag,
                GuildItemQuantity = i.Quantity,
                GuildItemCustomData = i.CustomData
            }));
            update.GuildBank.GuildCurrentStoredItems.Add(ToProto(snapshot.StoredItems));
            update.GuildMembers.Add(ToProto(snapshot.Members));

            PublishStorage(customerGuid, update, snapshot);
        }

        /// <summary>
        /// Announces a guild change to the members the repository read back. A change that failed threw before this, so
        /// it is announced to nobody.
        /// </summary>
        private static void PublishToMembers(Guid customerGuid, GuildToSend guild) =>
            Publish(customerGuid, guild.GuildMembers.Select(m => m.CharName), guild);

        /// <summary>
        /// Queues a message once for every open stream, within the tenant, of the named characters, however often a name
        /// is listed.
        /// </summary>
        private static void Publish(Guid customerGuid, IEnumerable<string> characterNames, GuildToSend message)
        {
            var names = new HashSet<string>(characterNames, StringComparer.Ordinal);
            foreach (ClientInfo client in Clients.Snapshot())
            {
                if (client.CustomerGuid == customerGuid && names.Contains(client.UserName))
                {
                    client.Enqueue(message);
                }
            }
        }

        /// <summary>
        /// Queues a storage snapshot for every open stream of a member, by CharacterID within the tenant. Each stream keeps
        /// the newest version it was given: a snapshot older than one already queued for it (two transfers that committed
        /// in one order and reached this point in the other) is dropped, since the newer one already holds its storage.
        /// </summary>
        private static void PublishStorage(Guid customerGuid, GuildToSend update, GuildStorageSnapshot snapshot)
        {
            var members = new HashSet<int>(snapshot.Members.Select(m => m.CharacterID));
            foreach (ClientInfo client in Clients.Snapshot())
            {
                if (client.CustomerGuid == customerGuid && client.CharacterID > 0 && members.Contains(client.CharacterID))
                {
                    client.EnqueueStorage(update, snapshot.GuildGuid, snapshot.StorageVersion);
                }
            }
        }

        private static IEnumerable<GuildStorageItem> ToProto(IEnumerable<GuildStorageEntry> stored) =>
            stored.Select(s => new GuildStorageItem
            {
                GuildItemId = s.ItemIDTag,
                GuildItemQuantity = s.Quantity,
                GuildItemCustomData = s.CustomData ?? ""
            });

        private static IEnumerable<GuildMemberInfo> ToProto(IEnumerable<GuildStorageMember> members) =>
            members.Select(m => new GuildMemberInfo
            {
                CharName = m.CharName ?? "",
                GuildRank = (GuildRank)m.GuildRank
            });

        /// <summary>
        /// The character storage acts for: the session's user and the CharacterID GetUserSession resolved for its selected
        /// character (exact name, same user). Null with session auth off or when the session has no such character.
        /// </summary>
        private static GuildStorageCaller StorageCaller(Guid customerGuid, GetUserSession session) =>
            session?.UserGuid is Guid userGuid && userGuid != Guid.Empty && session.CharacterID > 0
                ? new GuildStorageCaller { CustomerGUID = customerGuid, UserGUID = userGuid, CharacterID = session.CharacterID }
                : null;

        /// <summary>
        /// Parses the customer_guid the message carries; a malformed or empty one is InvalidArgument. Session auth is gated
        /// like Chat and Party (on unless OWS_GRPC_REQUIRE_SESSION_AUTH is "false").
        /// When it is on, the customerguid/usersessionguid metadata must resolve to a live session of that same customer,
        /// and, when characterName is given, the session's selected character must be that character. Returns the session,
        /// or null when session auth is off, since then nothing about the caller is verified.
        /// </summary>
        private async Task<(Guid CustomerGuid, GetUserSession Session)> ResolveCaller(string requestCustomerGuid, ServerCallContext context, string characterName)
        {
            if (!Guid.TryParse(requestCustomerGuid, out Guid customerGuid) || customerGuid == Guid.Empty)
            {
                throw new RpcException(new Status(StatusCode.InvalidArgument, "A valid customer_guid is required."));
            }

            if (!GrpcSessionAuth.IsRequired)
            {
                return (customerGuid, null);
            }

            GetUserSession session = await GetAuthorizedSession(context, customerGuid, characterName);
            if (session == null)
            {
                GrpcSessionAuth.LogRejected(context, "guild");
                throw new RpcException(new Status(StatusCode.Unauthenticated, "Invalid session for guild."));
            }

            return (customerGuid, session);
        }

        private async Task<GetUserSession> GetAuthorizedSession(ServerCallContext context, Guid requestCustomerGuid, string characterName)
        {
            if (!GrpcSessionAuth.TryReadCredentials(context, out Guid metaCustomerGuid, out Guid userSessionGuid))
            {
                return null;
            }

            // The message may only speak for the customer the session belongs to.
            if (metaCustomerGuid != requestCustomerGuid)
            {
                return null;
            }

            var session = await _usersRepository.GetUserSession(metaCustomerGuid, userSessionGuid);
            if (session == null || !session.UserGuid.HasValue)
            {
                return null;
            }

            bool characterMatches = characterName == null
                || string.Equals(session.SelectedCharacterName?.Trim(), characterName.Trim(), StringComparison.OrdinalIgnoreCase);
            return characterMatches ? session : null;
        }

    }

    /// <summary>The open guild streams, safe to change and read from any thread.</summary>
    public sealed class GuildClientRegistry
    {
        private readonly ConcurrentDictionary<Guid, ClientInfo> _clients = new ConcurrentDictionary<Guid, ClientInfo>();

        public void Add(ClientInfo client) => _clients[client.ConnectionId] = client;

        /// <summary>Removes this registration only, never another stream that shares its user ID or name.</summary>
        public void Remove(ClientInfo client) =>
            ((ICollection<KeyValuePair<Guid, ClientInfo>>)_clients).Remove(new KeyValuePair<Guid, ClientInfo>(client.ConnectionId, client));

        public IReadOnlyList<ClientInfo> Snapshot() => _clients.Values.ToArray();
    }

    public enum StorageEnqueue
    {
        Queued,

        /// <summary>The stream was already given a newer snapshot of that guild's storage; this one was dropped.</summary>
        Outdated,

        /// <summary>The stream is closed or too far behind; nothing was queued.</summary>
        Closed
    }

    public class ClientInfo
    {
        // A stream this far behind on storage updates is closed rather than left to grow without bound; the client
        // reconnects and gets a fresh snapshot.
        private const int OutboxCapacity = 256;

        /// <summary>
        /// How many messages other than storage may wait on one stream. Any session can send those to any character of
        /// its tenant, so more are dropped: they never close the stream or take the room storage updates need.
        /// </summary>
        public const int MessageCapacity = 64;

        private readonly Channel<(GuildToSend Message, bool Storage)> _outbox = Channel.CreateBounded<(GuildToSend Message, bool Storage)>(
            new BoundedChannelOptions(OutboxCapacity) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });

        private readonly object _gate = new object();

        // Queued messages other than storage, under _gate.
        private int _waitingMessages;

        // The newest storage version queued for this stream, per guild GUID.
        private readonly Dictionary<Guid, long> _storageVersions = new Dictionary<Guid, long>();

        /// <summary>This registration, unique even when two streams share a user ID or name.</summary>
        public Guid ConnectionId { get; } = Guid.NewGuid();

        public string Id { get; set; }
        public string UserName { get; set; }

        /// <summary>The tenant the stream registered under; storage updates go only to streams of the same tenant.</summary>
        public Guid CustomerGuid { get; set; }

        /// <summary>The character the session verified at registration; 0 when nothing was verified (session auth off).</summary>
        public int CharacterID { get; set; }

        public IServerStreamWriter<GuildToSend> serverStreamWriter { get; set; }

        /// <summary>
        /// Whether the session the stream registered with is still that session; checked before every write. Null when
        /// no session was verified (session auth off).
        /// </summary>
        public Func<Task<bool>> SessionCheck { get; set; }

        /// <summary>True once <see cref="SessionCheck"/> failed; the stream then wrote nothing more and ended.</summary>
        public bool SessionEnded { get; private set; }

        /// <summary>
        /// Queues a message other than a storage update. False when the stream is closed or <see cref="MessageCapacity"/>
        /// of them are already waiting; the message is then dropped and the stream stays open.
        /// </summary>
        public bool Enqueue(GuildToSend message)
        {
            lock (_gate)
            {
                if (_waitingMessages >= MessageCapacity || !_outbox.Writer.TryWrite((message, false)))
                {
                    return false;
                }

                _waitingMessages++;
                return true;
            }
        }

        /// <summary>
        /// Queues a storage snapshot unless this stream was already given a newer one of the same guild. The check and the
        /// queueing happen under one lock, so the stream receives each guild's snapshots in version order.
        /// </summary>
        public StorageEnqueue EnqueueStorage(GuildToSend message, Guid guildGuid, long version, bool allowSameVersion = false)
        {
            lock (_gate)
            {
                if (_storageVersions.TryGetValue(guildGuid, out long queued)
                    && (version < queued || (version == queued && !allowSameVersion)))
                {
                    return StorageEnqueue.Outdated;
                }

                if (!_outbox.Writer.TryWrite((message, true)))
                {
                    _outbox.Writer.TryComplete();
                    return StorageEnqueue.Closed;
                }

                _storageVersions[guildGuid] = version;
                return StorageEnqueue.Queued;
            }
        }

        /// <summary>
        /// The stream's only writer: sends what was queued, in order, until the call is cancelled, the stream fails, the
        /// session it registered with ends, or the outbox is closed. A failed write ends only this stream; whoever queued
        /// the message has already returned. A session check that fails, or cannot be made, ends the stream unwritten.
        /// </summary>
        public async Task RunAsync(CancellationToken cancellationToken)
        {
            try
            {
                await foreach ((GuildToSend message, bool storage) in _outbox.Reader.ReadAllAsync(cancellationToken))
                {
                    if (!storage)
                    {
                        lock (_gate)
                        {
                            _waitingMessages--;
                        }
                    }

                    if (SessionCheck != null && !await SessionCheck())
                    {
                        SessionEnded = true;
                        return;
                    }

                    await serverStreamWriter.WriteAsync(message);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception)
            {
                // The client went away during delivery.
            }
            finally
            {
                _outbox.Writer.TryComplete();
            }
        }
    }
}
