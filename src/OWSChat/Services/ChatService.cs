using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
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
using OWSShared.Implementations;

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
        /// Largest frame the chat stream sends. Every ServerMessage holds at most two names taken from received
        /// frames (a whisper's sender and recipient) plus at most MaxMessageLength chars of text, so it stays
        /// under three times the receive limit.
        /// </summary>
        public const int MaxSendMessageSize = 3 * MaxReceiveMessageSize;

        /// <summary>Message size limits for the chat gRPC service; Program.cs and the tests both apply this.</summary>
        public static void ConfigureGrpc(GrpcServiceOptions options)
        {
            options.MaxReceiveMessageSize = MaxReceiveMessageSize;
            options.MaxSendMessageSize = MaxSendMessageSize;
        }

        private sealed class Client
        {
            public string Name;
            public Guid? CustomerGuid;
            public Guid? UserGuid;
            public Guid? UserSessionGuid;
            public Sanction Mute;
            public DateTime MuteCheckedAt = DateTime.MinValue;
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
            // Bound the number of concurrent chat streams so a flood of connections can't
            // exhaust memory (each stream holds a bounded outbox channel and a writer task).
            using GrpcStreamGuard.ConnectionLease lease = GrpcStreamGuard.TryAcquireConnection();
            if (lease == null)
                throw new RpcException(new Status(StatusCode.ResourceExhausted, "Chat connection limit reached."));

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
                    var session = await _usersRepository.GetUserSession(customerGuid, userSessionGuid);
                    me.Name = session?.SelectedCharacterName?.Trim();
                    me.UserGuid = session?.UserGuid;
                    me.CustomerGuid = customerGuid;
                    me.UserSessionGuid = userSessionGuid;

                    if (!me.UserGuid.HasValue)
                        cause = GrpcSessionAuth.RejectCause.SessionMissingOrExpired;
                    else if (string.IsNullOrEmpty(me.Name))
                        cause = GrpcSessionAuth.RejectCause.NoSelectedCharacter;
                    // A failed read refuses the stream, as a failed session read above does. The error reaches the client
                    // as Unknown, not Unauthenticated, so it reconnects instead of asking the player to log in again.
                    else if (await IsBanned(me))
                        cause = GrpcSessionAuth.RejectCause.Banned;
                }

                if (cause.HasValue)
                    throw RejectSession(context, cause.Value);
            }

            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
            Task<GrpcSessionAuth.RejectCause?> sessionCheck = me.UserSessionGuid.HasValue
                ? CheckSessionLifetime(me, lifetime)
                : Task.FromResult<GrpcSessionAuth.RejectCause?>(null);
            GrpcSessionAuth.RejectCause? invalidSession;
            try
            {
                await RouteChat(requestStream, responseStream, me, context.CancellationToken, lifetime.Token);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
                // The call ended or its session was invalidated.
            }
            finally
            {
                lifetime.Cancel();
                invalidSession = await sessionCheck;
            }

            if (invalidSession.HasValue)
                throw RejectSession(context, invalidSession.Value);
        }

        private async Task RouteChat(IAsyncStreamReader<ClientMessage> requestStream,
            IServerStreamWriter<ServerMessage> responseStream, Client me, CancellationToken callCancellation,
            CancellationToken streamCancellation)
        {
            // The first frame identifies the client and is not broadcast as chat.
            // Cancel our wait independently of the transport so gRPC can send the final status.
            if (!await requestStream.MoveNext(callCancellation).WaitAsync(streamCancellation))
                return;

            streamCancellation.ThrowIfCancellationRequested();
            var first = requestStream.Current;
            if (string.IsNullOrWhiteSpace(first.PlayerName))
                return;

            me.Name ??= first.PlayerName.Trim();
            _clients.TryAdd(responseStream, me);

            // Per-connection message rate limit; over-limit messages are dropped, not broadcast.
            GrpcStreamGuard.MessageRateLimiter rateLimiter = GrpcStreamGuard.CreateMessageRateLimiter();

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
                        GetUserSession session = await _usersRepository.GetUserSession(client.CustomerGuid.Value, client.UserSessionGuid.Value)
                            .WaitAsync(cancellationToken);

                        if (session == null || session.UserGuid != client.UserGuid)
                            cause = GrpcSessionAuth.RejectCause.SessionMissingOrExpired;
                        else if (!string.Equals(session.SelectedCharacterName?.Trim(), client.Name, StringComparison.Ordinal))
                            cause = GrpcSessionAuth.RejectCause.CharacterMismatch;
                        // A ban only writes AccountSanctions; it does not end the session.
                        else if (await IsBanned(client).WaitAsync(cancellationToken))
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

        /// <summary>Whether the stream's account has a ban that is neither revoked nor expired.</summary>
        private async Task<bool> IsBanned(Client client) =>
            (await _sanctionsRepository.GetActive(client.CustomerGuid.Value, client.UserGuid.Value)).Ban != null;

        /// <summary>The sender's active mute, re-read from AccountSanctions at most every 30 s.</summary>
        private async Task<Sanction> GetActiveMute(Client sender)
        {
            if (!sender.UserGuid.HasValue || !sender.CustomerGuid.HasValue)
                return null;

            if (DateTime.UtcNow - sender.MuteCheckedAt > MuteRecheckInterval)
            {
                try
                {
                    sender.Mute = (await _sanctionsRepository.GetActive(sender.CustomerGuid.Value, sender.UserGuid.Value)).Mute;
                    sender.MuteCheckedAt = DateTime.UtcNow;
                }
                catch (Exception)
                {
                    // Keep the last known state; the next message retries.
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

            Sanction mute = await GetActiveMute(sender);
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
                        var members = messageType == ChatType.MessageTypeParty
                            ? await _membershipRepository.GetPartyMembers(sender.CustomerGuid.Value, sender.Name)
                            : await _membershipRepository.GetGuildMembers(sender.CustomerGuid.Value, sender.Name);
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

            if (messageType == ChatType.MessageTypeWhisper)
            {
                SendWhisper(sender, recipientName, text);
                return;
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
                // Every channel names its audience; a channel without a case here reaches no one. Whispers went out above.
                bool deliver = messageType switch
                {
                    ChatType.MessageTypeGeneral or ChatType.MessageTypeTrade => true,
                    ChatType.MessageTypeParty or ChatType.MessageTypeGuild =>
                        client.CustomerGuid == sender.CustomerGuid && groupMembers.Contains(client.Name),
                    _ => false
                };

                if (deliver)
                    client.Outbox.Writer.TryWrite(outgoing);
            }
        }

        /// <summary>
        /// Delivers a whisper and echoes it to the sender, or tells the sender it was not delivered. Only a recipient
        /// stream that took the message counts: one can close between being found and being written to.
        /// </summary>
        private void SendWhisper(Client sender, string recipientName, string text)
        {
            // Character names are unique per customer ignoring case, so a match in any case is the right player.
            List<Client> recipients = _clients.Values.Where(client =>
                client.CustomerGuid == sender.CustomerGuid
                && string.Equals(client.Name, recipientName, StringComparison.OrdinalIgnoreCase)).ToList();

            var outgoing = new ServerMessage
            {
                MessageType = ChatType.MessageTypeWhisper,
                PlayerName = sender.Name,
                RecipientName = recipients.FirstOrDefault()?.Name ?? recipientName,
                Chat = new ServerMessageChat
                {
                    Now = DateTime.UtcNow.ToString("O"),
                    Text = text
                }
            };

            bool delivered = false;
            foreach (var recipient in recipients)
                delivered |= recipient.Outbox.Writer.TryWrite(outgoing);

            LogChat(sender, ChatType.MessageTypeWhisper, outgoing.RecipientName, text, dropped: !delivered);

            if (!delivered)
            {
                // The text shortens the typed name, which can be almost as long as a received frame.
                string shownName = TextTruncation.Truncate(recipientName, DefaultPublicAPIInputValidation.MaxCharacterNameLength);
                sender.Outbox.Writer.TryWrite(new ServerMessage
                {
                    MessageType = ChatType.MessageTypeWhisper,
                    PlayerName = "[Server]",
                    RecipientName = recipientName,
                    Chat = new ServerMessageChat
                    {
                        Now = DateTime.UtcNow.ToString("O"),
                        Text = $"Message not delivered: {shownName} is not online."
                    }
                });
                return;
            }

            // A whisper to oneself already arrived above; don't echo it a second time.
            foreach (var client in _clients.Values)
            {
                if (client.CustomerGuid == sender.CustomerGuid
                    && string.Equals(client.Name, sender.Name, StringComparison.Ordinal)
                    && !recipients.Contains(client))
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
