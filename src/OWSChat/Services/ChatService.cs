using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using ChatServiceApp.Protos;
using Grpc.AspNetCore.Server;
using Grpc.Core;
using OWSData.Models.Composites;
using OWSData.Models.StoredProcs;
using OWSData.Repositories.Interfaces;
using OWSShared;
using OWSShared.Grpc;

namespace OWSChat.Service
{
    public class ChatService : ChatApp.ChatAppBase
    {
        private static readonly TimeSpan MuteRecheckInterval = TimeSpan.FromSeconds(30);
        protected virtual TimeSpan SessionRecheckInterval => TimeSpan.FromSeconds(30);

        /// <summary>
        /// Longest chat text, in UTF-16 chars after trimming, that the server fans out. The Unreal client
        /// clamps outgoing chat to 140, so this only stops crafted clients. Longer messages are rejected
        /// rather than broadcast to every connected client.
        /// </summary>
        public const int MaxMessageLength = 500;

        /// <summary>
        /// Largest frame the chat stream accepts. A legitimate ClientMessage is MaxMessageLength chars
        /// (at most 3 UTF-8 bytes each) plus two character names, far below this; without it gRPC's
        /// 4 MB default lets one frame carry megabytes of text into the service.
        /// </summary>
        public const int MaxReceiveMessageSize = 16 * 1024;

        /// <summary>
        /// Largest frame the chat stream sends. Every ServerMessage holds one name taken from a received
        /// frame plus at most MaxMessageLength chars of text, so it stays under twice the receive limit.
        /// </summary>
        public const int MaxSendMessageSize = 2 * MaxReceiveMessageSize;

        /// <summary>Message size limits for the chat gRPC service; Program.cs and the tests both apply this.</summary>
        public static void ConfigureGrpc(GrpcServiceOptions options)
        {
            options.MaxReceiveMessageSize = MaxReceiveMessageSize;
            options.MaxSendMessageSize = MaxSendMessageSize;
        }

        /// <summary>
        /// Sizes the session-lookup caps to the chat process's Postgres pool, named by its connection string, so
        /// stalled lookups can't take every pooled connection. Program.cs and the tests both apply this; null
        /// clears it, leaving only the OWS_CHAT_MAX_PENDING_SESSION_LOOKUPS settings.
        /// </summary>
        public static void UseDatabasePool(string connectionString) => ChatAdmissionGuard.UseDatabasePool(connectionString);

        private sealed class Client
        {
            public string Name;
            public Guid? CustomerGuid;
            public Guid? UserGuid;
            public Guid? UserSessionGuid;
            public Sanction Mute;
            public DateTime MuteCheckedAt = DateTime.MinValue;
            public SemaphoreSlim QuerySlot; // The account's, shared by its streams; null without session auth.
            public Channel<ServerMessage> Outbox = Channel.CreateBounded<ServerMessage>(new BoundedChannelOptions(128)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.DropOldest
            });
        }

        private static readonly ConcurrentDictionary<IServerStreamWriter<ServerMessage>, Client> _clients
            = new ConcurrentDictionary<IServerStreamWriter<ServerMessage>, Client>();

        private readonly IUsersRepository _usersRepository;
        private readonly ISanctionsRepository _sanctionsRepository;
        private readonly ChatLogWriter _chatLog;
        private readonly IChatMembershipRepository _membershipRepository;

        public ChatService(IUsersRepository usersRepository, ISanctionsRepository sanctionsRepository, ChatLogWriter chatLog,
            IChatMembershipRepository membershipRepository)
        {
            _usersRepository = usersRepository;
            _sanctionsRepository = sanctionsRepository;
            _chatLog = chatLog;
            _membershipRepository = membershipRepository;
        }

        public override async Task Chat(
            IAsyncStreamReader<ClientMessage> requestStream,
            IServerStreamWriter<ServerMessage> responseStream,
            ServerCallContext context)
        {
            // Before it authenticates a stream holds only a session-lookup slot (LookUpSession), which has its own
            // caps, total and per address, and is bounded by the handshake timeout. Stream slots are taken after.
            var me = new Client();
            if (GrpcSessionAuth.IsRequired)
            {
                GrpcSessionAuth.RejectCause? cause = null;
                if (!GrpcSessionAuth.TryReadCredentials(context, out Guid customerGuid, out Guid userSessionGuid))
                {
                    cause = GrpcSessionAuth.RejectCause.NoCredentials;
                }
                else
                {
                    (GetUserSession session, cause) =
                        await LookUpSession(customerGuid, userSessionGuid, context.Peer, context.CancellationToken);
                    me.Name = session?.SelectedCharacterName?.Trim();
                    me.UserGuid = session?.UserGuid;
                    me.CustomerGuid = customerGuid;
                    me.UserSessionGuid = userSessionGuid;
                }

                if (cause.HasValue)
                    throw RejectSession(context, cause.Value);
            }

            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);

            // Bound the number of concurrent chat streams, globally and per address, so a flood of connections
            // can't exhaust memory (each stream holds a bounded outbox channel and a writer task).
            // An authenticated stream takes its slots through its account: at most two streams per account,
            // and a third replaces the oldest and inherits its global slot, and its address slot when both
            // share an address, so it gets in even when the pool or its address is full. The replaced stream
            // ends at once, and an address slot it did not pass on is freed even if its transport has a
            // pending write.
            bool replaced = false;
            using var userLease = me.UserGuid is Guid userGuid
                ? ChatAdmissionGuard.TryAdmitUser(userGuid, context.Peer, () =>
                {
                    replaced = true;
                    try { lifetime.Cancel(); }
                    catch (ObjectDisposedException) { /* The old call already finished. */ }
                }) : null;
            // Session auth disabled: no account, so an address slot and a global slot of its own.
            using var addressLease = me.UserGuid.HasValue ? null : ChatAdmissionGuard.TryAcquireAddress(context.Peer);
            using GrpcStreamGuard.ConnectionLease lease = addressLease == null ? null : GrpcStreamGuard.TryAcquireConnection();
            if (userLease == null && lease == null)
                throw new RpcException(new Status(StatusCode.ResourceExhausted, "Chat connection limit reached."));

            // Authenticated streams share the account's budget, including across reconnects, and its query slot.
            var rateLimiter = userLease?.RateLimiter ?? GrpcStreamGuard.CreateMessageRateLimiter();
            me.QuerySlot = userLease?.QuerySlot;

            Task<GrpcSessionAuth.RejectCause?> sessionCheck = me.UserSessionGuid.HasValue
                ? CheckSessionLifetime(me, lifetime)
                : Task.FromResult<GrpcSessionAuth.RejectCause?>(null);
            GrpcSessionAuth.RejectCause? invalidSession;
            try
            {
                await RouteChat(requestStream, responseStream, me, rateLimiter, context.CancellationToken, lifetime.Token);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
                // The call ended, its session was invalidated, or a newer stream replaced it.
            }
            finally
            {
                lifetime.Cancel();
                invalidSession = await sessionCheck;
            }

            if (invalidSession.HasValue)
                throw RejectSession(context, invalidSession.Value);
            if (replaced)
                throw new RpcException(new Status(StatusCode.Aborted, "Chat stream replaced by a newer connection for this account."));
        }

        private async Task RouteChat(IAsyncStreamReader<ClientMessage> requestStream,
            IServerStreamWriter<ServerMessage> responseStream, Client me, GrpcStreamGuard.MessageRateLimiter rateLimiter,
            CancellationToken callCancellation, CancellationToken streamCancellation)
        {
            // The first frame identifies the client and is not broadcast as chat. A client that never sends
            // it would hold its admission slots until the transport drops, so the wait is bounded.
            // Cancel our wait independently of the transport so gRPC can send the final status.
            using (var handshake = CancellationTokenSource.CreateLinkedTokenSource(streamCancellation))
            {
                handshake.CancelAfter(ChatAdmissionGuard.HandshakeTimeout);
                try
                {
                    if (!await requestStream.MoveNext(callCancellation).WaitAsync(handshake.Token))
                        return;
                }
                catch (OperationCanceledException) when (!streamCancellation.IsCancellationRequested)
                {
                    throw new RpcException(new Status(StatusCode.DeadlineExceeded, "Chat first frame timed out."));
                }
            }

            streamCancellation.ThrowIfCancellationRequested();
            var first = requestStream.Current;
            if (string.IsNullOrWhiteSpace(first.PlayerName))
                return;

            me.Name ??= first.PlayerName.Trim();
            _clients.TryAdd(responseStream, me);

            var writerLoop = Task.Run(async () =>
            {
                try
                {
                    await foreach (var msg in me.Outbox.Reader.ReadAllAsync(streamCancellation))
                    {
                        streamCancellation.ThrowIfCancellationRequested();
                        await responseStream.WriteAsync(msg).WaitAsync(streamCancellation);
                    }
                }
                catch
                {
                    // Client disconnected or call was cancelled.
                }
            });

            try
            {
                while (await requestStream.MoveNext(callCancellation).WaitAsync(streamCancellation))
                {
                    streamCancellation.ThrowIfCancellationRequested();
                    if (!rateLimiter.Allow())
                        continue;

                    await BroadcastFrom(requestStream.Current, me, streamCancellation).WaitAsync(streamCancellation);
                }
            }
            finally
            {
                _clients.TryRemove(responseStream, out _);
                me.Outbox.Writer.TryComplete();
                await writerLoop;
            }
        }

        /// <summary>
        /// Reads the stream's session and its account's ban (ReadSessionAndBan) under a pending-lookup slot rather
        /// than a global stream slot, and gives up after the handshake timeout, which covers both reads. The slot is
        /// freed when the queries themselves finish, not when the stream gives up, so the cap also bounds how many
        /// lookups can be running against the database, in total and from one address. The running query is cancelled
        /// when the call ends or the timeout passes, so a dropped call normally hands its slot back as soon as the
        /// database stops the command.
        /// </summary>
        private async Task<(GetUserSession Session, GrpcSessionAuth.RejectCause? Cause)> LookUpSession(Guid customerGuid,
            Guid userSessionGuid, string peer, CancellationToken callCancellation)
        {
            IDisposable pending = ChatAdmissionGuard.TryBeginSessionLookup(peer);
            if (pending == null)
                throw new RpcException(new Status(StatusCode.ResourceExhausted, "Too many chat session checks in progress."));

            var queryCancellation = CancellationTokenSource.CreateLinkedTokenSource(callCancellation);
            queryCancellation.CancelAfter(ChatAdmissionGuard.HandshakeTimeout);
            Task<(GetUserSession, GrpcSessionAuth.RejectCause?)> lookup =
                ReadSessionAndBan(customerGuid, userSessionGuid, queryCancellation.Token);
            _ = lookup.ContinueWith(finished =>
            {
                _ = finished.Exception; // Observed here in case the stream stopped waiting.
                queryCancellation.Dispose();
                pending.Dispose();
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

            try
            {
                // Also bounded here, in case the repository finishes late despite the cancellation.
                return await lookup.WaitAsync(ChatAdmissionGuard.HandshakeTimeout, callCancellation);
            }
            catch (Exception ex) when (ex is TimeoutException ||
                (ex is OperationCanceledException && !callCancellation.IsCancellationRequested))
            {
                throw new RpcException(new Status(StatusCode.DeadlineExceeded, "Chat session check timed out."));
            }
        }

        /// <summary>
        /// Reads the session and then, if it can chat, the account's ban: one query at a time, so a lookup slot never
        /// holds more than one pooled connection. Cause says why the stream must be refused, or is null.
        /// </summary>
        private async Task<(GetUserSession Session, GrpcSessionAuth.RejectCause? Cause)> ReadSessionAndBan(Guid customerGuid,
            Guid userSessionGuid, CancellationToken cancellationToken)
        {
            GetUserSession session = await _usersRepository.GetUserSession(customerGuid, userSessionGuid, cancellationToken);
            if (session?.UserGuid is not Guid userGuid)
                return (session, GrpcSessionAuth.RejectCause.SessionMissingOrExpired);
            if (string.IsNullOrWhiteSpace(session.SelectedCharacterName))
                return (session, GrpcSessionAuth.RejectCause.NoSelectedCharacter);

            // A failed read refuses the stream, as a failed session read above does. The error reaches the client
            // as Unknown, not Unauthenticated, so it reconnects instead of asking the player to log in again.
            return (session, await IsBanned(customerGuid, userGuid, cancellationToken) ? GrpcSessionAuth.RejectCause.Banned : null);
        }

        /// <summary>
        /// Re-reads the stream's session and the account's ban every SessionRecheckInterval. Returns why the stream may
        /// not continue after cancelling it, or null when the stream ended first.
        /// </summary>
        private async Task<GrpcSessionAuth.RejectCause?> CheckSessionLifetime(Client client, CancellationTokenSource lifetime)
        {
            CancellationToken cancellationToken = lifetime.Token;
            try
            {
                while (true)
                {
                    await Task.Delay(SessionRecheckInterval, cancellationToken);

                    GrpcSessionAuth.RejectCause cause;
                    try
                    {
                        GetUserSession session = await _usersRepository.GetUserSession(client.CustomerGuid.Value,
                            client.UserSessionGuid.Value, cancellationToken).WaitAsync(cancellationToken);

                        if (session == null || session.UserGuid != client.UserGuid)
                            cause = GrpcSessionAuth.RejectCause.SessionMissingOrExpired;
                        else if (!string.Equals(session.SelectedCharacterName?.Trim(), client.Name, StringComparison.Ordinal))
                            cause = GrpcSessionAuth.RejectCause.CharacterMismatch;
                        // A ban only writes AccountSanctions; it does not end the session.
                        else if (await IsBanned(client.CustomerGuid.Value, client.UserGuid.Value, cancellationToken)
                            .WaitAsync(cancellationToken))
                            cause = GrpcSessionAuth.RejectCause.Banned;
                        else
                            continue;
                    }
                    catch (Exception)
                    {
                        // Keep the stream open during a database failure and retry on the next check.
                        cancellationToken.ThrowIfCancellationRequested();
                        continue;
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                    lifetime.Cancel();
                    return cause;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return null;
            }
        }

        private static RpcException RejectSession(ServerCallContext context, GrpcSessionAuth.RejectCause cause)
        {
            GrpcSessionAuth.LogRejected(context, "chat", cause);
            return new RpcException(new Status(StatusCode.Unauthenticated, "Invalid session for chat."));
        }

        /// <summary>
        /// Runs a query for one of the account's messages, one at a time across its streams. The slot is freed when the
        /// query itself ends, not when the stream stops waiting for it (see BroadcastFrom's caller). Only streams with an
        /// account get here: the others have no trusted identity to query for.
        /// </summary>
        private static async Task<T> QueryForAccount<T>(Client sender, Func<Task<T>> query, CancellationToken cancellationToken)
        {
            await sender.QuerySlot.WaitAsync(cancellationToken);
            try
            {
                return await query();
            }
            finally
            {
                sender.QuerySlot.Release();
            }
        }

        /// <summary>Whether the account has a ban that is neither revoked nor expired.</summary>
        private async Task<bool> IsBanned(Guid customerGuid, Guid userGuid, CancellationToken cancellationToken) =>
            (await _sanctionsRepository.GetActive(customerGuid, userGuid, cancellationToken)).Ban != null;

        /// <summary>The sender's active mute, re-read from AccountSanctions at most every 30 s.</summary>
        private async Task<Sanction> GetActiveMute(Client sender, CancellationToken cancellationToken)
        {
            if (!sender.UserGuid.HasValue || !sender.CustomerGuid.HasValue)
                return null;

            if (DateTime.UtcNow - sender.MuteCheckedAt > MuteRecheckInterval)
            {
                try
                {
                    sender.Mute = (await QueryForAccount(sender,
                        () => _sanctionsRepository.GetActive(sender.CustomerGuid.Value, sender.UserGuid.Value, cancellationToken),
                        cancellationToken)).Mute;
                    sender.MuteCheckedAt = DateTime.UtcNow;
                }
                catch (Exception)
                {
                    // Keep the last known state; the next message retries. If the stream ended, the caller stops.
                }
            }

            Sanction mute = sender.Mute;
            return mute != null && (!mute.ExpiresAt.HasValue || mute.ExpiresAt.Value > DateTime.UtcNow) ? mute : null;
        }

        private async Task BroadcastFrom(ClientMessage incoming, Client sender, CancellationToken cancellationToken)
        {
            if (incoming.Chat == null)
                return;

            var text = incoming.Chat.Text?.Trim();
            if (string.IsNullOrWhiteSpace(text))
                return;

            var messageType = incoming.MesssageType;
            var recipientName = incoming.Chat.RecipientName?.Trim();

            // proto3 enums are open: a crafted frame can carry any integer. Unreal clients narrow the type to
            // uint8 (260 arrives as 4, Whisper), so an undeclared value would reach everyone styled as another
            // channel. Only route declared channels.
            if (!Enum.IsDefined(messageType))
            {
                sender.Outbox.Writer.TryWrite(new ServerMessage
                {
                    MessageType = ChatType.MessageTypeGeneral,
                    PlayerName = "[Server]",
                    Chat = new ServerMessageChat { Now = DateTime.UtcNow.ToString("O"), Text = "Unknown chat channel." }
                });
                return;
            }

            if (messageType == ChatType.MessageTypeWhisper && string.IsNullOrWhiteSpace(recipientName))
                return;

            if (text.Length > MaxMessageLength)
            {
                LogChat(sender, messageType, recipientName, text, dropped: true);
                sender.Outbox.Writer.TryWrite(new ServerMessage
                {
                    MessageType = ChatType.MessageTypeGeneral,
                    PlayerName = "[Server]",
                    Chat = new ServerMessageChat
                    {
                        Now = DateTime.UtcNow.ToString("O"),
                        Text = $"Message not sent: chat messages can be at most {MaxMessageLength} characters."
                    }
                });
                return;
            }

            Sanction mute = await GetActiveMute(sender, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (mute != null)
            {
                LogChat(sender, messageType, recipientName, text, dropped: true);
                sender.Outbox.Writer.TryWrite(new ServerMessage
                {
                    MessageType = ChatType.MessageTypeGeneral,
                    PlayerName = "[Server]",
                    Chat = new ServerMessageChat { Now = DateTime.UtcNow.ToString("O"), Text = mute.PlayerMessage() }
                });
                return;
            }

            HashSet<string> groupMembers = null;
            if (messageType == ChatType.MessageTypeParty || messageType == ChatType.MessageTypeGuild)
            {
                string group = messageType == ChatType.MessageTypeParty ? "party" : "guild";
                string rejection = null;
                if (!sender.CustomerGuid.HasValue)
                {
                    // Auth-disabled development streams have no trusted tenant/character identity.
                    rejection = $"Sign in to use {group} chat.";
                }
                else
                {
                    // Resolve sender and recipients together for every send: never retain stale membership
                    // on a long-lived stream after a leave, kick, disband or character joining another group.
                    try
                    {
                        var members = await QueryForAccount(sender, () => messageType == ChatType.MessageTypeParty
                            ? _membershipRepository.GetPartyMembers(sender.CustomerGuid.Value, sender.Name, cancellationToken)
                            : _membershipRepository.GetGuildMembers(sender.CustomerGuid.Value, sender.Name, cancellationToken),
                            cancellationToken);
                        groupMembers = new HashSet<string>(members, StringComparer.OrdinalIgnoreCase);
                        if (!groupMembers.Contains(sender.Name))
                            rejection = $"You're not in a {group}.";
                    }
                    catch (Exception)
                    {
                        // Fail closed when membership cannot be verified; never fall back to a broadcast.
                        rejection = $"Unable to verify {group} membership. Please try again.";
                    }
                }

                cancellationToken.ThrowIfCancellationRequested();
                if (rejection != null)
                {
                    LogChat(sender, messageType, recipientName, text, dropped: true);
                    sender.Outbox.Writer.TryWrite(new ServerMessage
                    {
                        MessageType = messageType,
                        PlayerName = "[Server]",
                        Chat = new ServerMessageChat { Now = DateTime.UtcNow.ToString("O"), Text = rejection }
                    });
                    return;
                }
            }

            LogChat(sender, messageType, recipientName, text, dropped: false);
            var outgoing = new ServerMessage
            {
                MessageType = messageType,
                PlayerName = sender.Name,
                Chat = new ServerMessageChat
                {
                    Now = DateTime.UtcNow.ToString("O"),
                    Text = text
                }
            };

            foreach (var client in _clients.Values)
            {
                // Every channel names its audience; a channel without a case here reaches no one.
                bool deliver = messageType switch
                {
                    ChatType.MessageTypeGeneral or ChatType.MessageTypeTrade => true,
                    ChatType.MessageTypeParty or ChatType.MessageTypeGuild =>
                        client.CustomerGuid == sender.CustomerGuid && groupMembers.Contains(client.Name),
                    ChatType.MessageTypeWhisper =>
                        client.CustomerGuid == sender.CustomerGuid
                        && (string.Equals(client.Name, sender.Name, StringComparison.Ordinal)
                            || string.Equals(client.Name, recipientName, StringComparison.Ordinal)),
                    _ => false
                };

                if (deliver)
                    client.Outbox.Writer.TryWrite(outgoing);
            }
        }

        private void LogChat(Client sender, ChatType messageType, string recipientName, string text, bool dropped)
        {
            if (!sender.CustomerGuid.HasValue)
                return;

            _chatLog.Enqueue(new ChatLogEntry
            {
                CustomerGUID = sender.CustomerGuid.Value,
                CreateDate = DateTime.UtcNow,
                Channel = messageType switch
                {
                    ChatType.MessageTypeTrade => "trade",
                    ChatType.MessageTypeGuild => "guild",
                    ChatType.MessageTypeParty => "party",
                    ChatType.MessageTypeWhisper => "whisper",
                    _ => "general"
                },
                SenderName = sender.Name,
                SenderUserGUID = sender.UserGuid,
                TargetName = messageType == ChatType.MessageTypeWhisper ? recipientName : null,
                Message = TextTruncation.Truncate(text, 2000),
                Dropped = dropped
            });
        }
    }
}
