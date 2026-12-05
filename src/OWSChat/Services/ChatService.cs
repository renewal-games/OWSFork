using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using ChatServiceApp.Protos;
using Grpc.AspNetCore.Server;
using Grpc.Core;
using Microsoft.Extensions.Options;
using OWSData.Models.Composites;
using OWSData.Models.StoredProcs;
using OWSData.Repositories.Interfaces;
using OWSShared.Grpc;

namespace OWSChat.Service
{
    public class ChatService : ChatApp.ChatAppBase
    {
        private readonly TimeSpan _recheckInterval;
        private readonly TimeSpan _writeDrainTimeout;
        private readonly TimeSpan _lookupTimeout;
        private static readonly TimeSpan MinimumWait = TimeSpan.FromMilliseconds(1);
        // CancelAfter rejects delays over int.MaxValue ms; a deadline further away than that is left to later checks.
        private static readonly TimeSpan MaxTimerDelay = TimeSpan.FromMilliseconds(int.MaxValue);
        // Consecutive failed revalidation lookups after which a stream is closed as unverifiable.
        private const int MaxLookupFailures = 3;

        private static readonly Status InvalidSession = new(StatusCode.Unauthenticated, "Invalid session for chat.");
        private static readonly Status ExpiredSession = new(StatusCode.Unauthenticated, "Chat session expired.");
        // The session may still be valid, so close with a retryable status: Unauthenticated tells the client its
        // login was rejected and stops it reconnecting.
        private static readonly Status UnverifiableSession = new(StatusCode.Unavailable, "Unable to verify chat session; reconnect.");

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

        private sealed class Client
        {
            public string Name;
            public Guid? CustomerGuid;
            public Guid? UserGuid;
            public Guid? UserSessionGuid;
            public DateTime? ExpiresAt;
            public Sanction Mute;
            // The transport write itself, kept so the handler can wait for it: cancelling only the wait around a
            // write the peer is not reading leaves it in flight, and the handler must not return before it ends.
            public Task PendingWrite = Task.CompletedTask;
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
            IChatMembershipRepository membershipRepository, IOptions<ChatSessionOptions> options = null)
        {
            _usersRepository = usersRepository;
            _sanctionsRepository = sanctionsRepository;
            _chatLog = chatLog;
            _membershipRepository = membershipRepository;
            var settings = options?.Value ?? new ChatSessionOptions();
            _recheckInterval = settings.RecheckInterval;
            _writeDrainTimeout = settings.WriteDrainTimeout;
            _lookupTimeout = settings.LookupTimeout;
            if (_recheckInterval <= TimeSpan.Zero || _writeDrainTimeout <= TimeSpan.Zero || _lookupTimeout <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(options));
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

            // With session auth on, the stream speaks as the session's character, not the name the client sends.
            var me = new Client();
            if (GrpcSessionAuth.IsRequired)
            {
                if (GrpcSessionAuth.TryReadCredentials(context, out Guid customerGuid, out Guid userSessionGuid))
                {
                    me.CustomerGuid = customerGuid;
                    me.UserSessionGuid = userSessionGuid;
                }

                if (!me.UserSessionGuid.HasValue || !await Admit(me, context))
                    throw Reject(context, InvalidSession);
            }

            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
            Task<Status?> sessionCheck = me.UserSessionGuid.HasValue
                ? CheckSessionLifetime(me, lifetime)
                : Task.FromResult<Status?>(null);
            Status? ended;
            try
            {
                await RouteChat(requestStream, responseStream, me, context, lifetime.Token);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
                // The call ended or its session was invalidated.
            }
            finally
            {
                lifetime.Cancel();
                ended = await sessionCheck;
            }

            if (ended is Status status)
                throw status.StatusCode == StatusCode.Unauthenticated ? Reject(context, status) : new RpcException(status);
        }

        private async Task RouteChat(IAsyncStreamReader<ClientMessage> requestStream,
            IServerStreamWriter<ServerMessage> responseStream, Client me, ServerCallContext context,
            CancellationToken streamCancellation)
        {
            CancellationToken callCancellation = context.CancellationToken;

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
                        me.PendingWrite = responseStream.WriteAsync(msg);
                        await me.PendingWrite.WaitAsync(streamCancellation);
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
                await DrainPendingWrite(me.PendingWrite, context);
            }
        }

        // gRPC's server writer here cannot cancel a write, so a peer applying backpressure gets the drain timeout
        // to read it. After that the HTTP/2 stream is reset, which makes the transport fail the write. Either way
        // the handler returns, and the call ends, only once the write has finished.
        private async Task DrainPendingWrite(Task write, ServerCallContext context)
        {
            if (!write.IsCompleted && await Task.WhenAny(write, Task.Delay(_writeDrainTimeout)) != write)
            {
                Microsoft.AspNetCore.Http.HttpContext httpContext = null;
                try { httpContext = context.GetHttpContext(); }
                catch (InvalidOperationException) { }
                httpContext?.Abort();
                Serilog.Log.Warning("chat stream reset: the peer did not read a pending response within {Timeout}", _writeDrainTimeout);
            }

            try { await write; }
            catch
            {
                // The peer disconnected or the stream was reset.
            }
        }

        /// <summary>
        /// Re-reads the stream's session and sanctions every recheck interval and ends the stream at its known
        /// expiry. Runs independently of incoming messages so idle listeners lose access as well. Cancels
        /// <paramref name="lifetime"/> and returns the status to end the call with, or null once the call ends.
        /// </summary>
        private async Task<Status?> CheckSessionLifetime(Client client, CancellationTokenSource lifetime)
        {
            CancellationToken stop = lifetime.Token;
            try
            {
                Status ended = await Revalidate(client, stop);
                lifetime.Cancel();
                return ended;
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                return null;
            }
            catch
            {
                // Never leave a stream running unchecked.
                lifetime.Cancel();
                throw;
            }
        }

        /// <summary>
        /// Reads the session and sanctions for a new stream. A lookup that fails or outlives the lookup timeout is
        /// cancelled in the database and refused with a retryable status.
        /// </summary>
        private async Task<bool> Admit(Client client, ServerCallContext context)
        {
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
            attempt.CancelAfter(_lookupTimeout);
            Task<bool> check = Authorize(client, attempt.Token);
            try
            {
                return await check.WaitAsync(attempt.Token);
            }
            catch (Exception) when (!context.CancellationToken.IsCancellationRequested)
            {
                Observe(check);
                throw new RpcException(UnverifiableSession);
            }
        }

        private async Task<Status> Revalidate(Client client, CancellationToken stop)
        {
            int failures = 0;
            // This stream's last check. Its token is cancelled when it times out, the session's deadline passes or
            // the stream ends, which aborts the pool wait or the query. Until it has finished unwinding no new check
            // starts, so a database that ignores or is slow to act on cancellation never holds more than one
            // connection or pool slot for this stream.
            Task<bool> inFlight = Task.FromResult(true);
            // The lookup cadence runs on a monotonic clock and the session deadline on the wall clock.
            // A timer can fire slightly before the deadline it was set for, so a wait that ends early
            // just waits again (at least 1 ms, since Task.Delay truncates sub-millisecond delays to 0)
            // and spends no lookup before the interval is really up.
            var sinceLookup = Stopwatch.StartNew();
            while (true)
            {
                var untilExpiry = client.ExpiresAt.HasValue ? client.ExpiresAt.Value - DateTime.UtcNow : TimeSpan.MaxValue;
                if (untilExpiry <= TimeSpan.Zero)
                    return ExpiredSession;

                var untilLookup = _recheckInterval - sinceLookup.Elapsed;
                if (untilLookup > TimeSpan.Zero)
                {
                    var delay = untilExpiry < untilLookup ? untilExpiry : untilLookup;
                    await Task.Delay(delay < MinimumWait ? MinimumWait : delay, stop);
                    continue;
                }

                sinceLookup.Restart();
                if (!inFlight.IsCompleted)
                {
                    // The previous check was cancelled but has not finished; it still counts against the stream.
                    if (++failures >= MaxLookupFailures)
                        return UnverifiableSession;
                    continue;
                }

                // The known deadline holds while a lookup is in flight, so a slow lookup cannot carry the
                // stream past it. CancelAfter's timer is monotonic and may fire slightly early.
                using var lookup = CancellationTokenSource.CreateLinkedTokenSource(stop);
                if (untilExpiry < MaxTimerDelay)
                    lookup.CancelAfter(untilExpiry < MinimumWait ? MinimumWait : untilExpiry);
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(lookup.Token);
                attempt.CancelAfter(_lookupTimeout);
                inFlight = Authorize(client, attempt.Token);
                try
                {
                    if (!await inFlight.WaitAsync(attempt.Token))
                        return InvalidSession;
                    failures = 0;
                }
                catch (OperationCanceledException) when (lookup.IsCancellationRequested && !stop.IsCancellationRequested)
                {
                    Observe(inFlight);
                    DateTime deadline = client.ExpiresAt.Value;
                    while (DateTime.UtcNow < deadline)
                        await Task.Delay(MinimumWait, stop);
                    return ExpiredSession;
                }
                catch (Exception) when (!stop.IsCancellationRequested)
                {
                    // Bound access during a lookup outage; a timed-out lookup also counts as a failure.
                    Observe(inFlight);
                    if (++failures >= MaxLookupFailures)
                        return UnverifiableSession;
                }
                catch
                {
                    Observe(inFlight);
                    throw;
                }
            }
        }

        /// <summary>
        /// Whether the stream's session exists, is unexpired and names a character, and the account is not banned.
        /// Once the stream is admitted the session must also still belong to the same user and character.
        /// Records the user, character, expiry and mute on success. Both lookups run under
        /// <paramref name="cancellationToken"/>, so cancelling it aborts the database work as well as the wait.
        /// </summary>
        private async Task<bool> Authorize(Client client, CancellationToken cancellationToken)
        {
            var session = await _usersRepository.GetUserSession(client.CustomerGuid.Value, client.UserSessionGuid.Value,
                cancellationToken);
            string name = session?.SelectedCharacterName?.Trim();
            if (session == null || !session.UserGuid.HasValue || string.IsNullOrEmpty(name) || session.ExpiresAt <= DateTime.UtcNow)
                return false;
            if (client.UserGuid.HasValue &&
                (session.UserGuid != client.UserGuid || !string.Equals(name, client.Name, StringComparison.Ordinal)))
                return false;

            var sanctions = await _sanctionsRepository.GetActive(client.CustomerGuid.Value, session.UserGuid.Value,
                cancellationToken);
            if (sanctions.Ban != null)
                return false;

            client.UserGuid = session.UserGuid;
            client.Name = name;
            client.ExpiresAt = session.ExpiresAt;
            client.Mute = sanctions.Mute;
            return true;
        }

        /// <summary>Observes the outcome of a check the stream stopped waiting for, so its failure is not left unobserved.</summary>
        private static void Observe(Task check) =>
            check.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

        private static RpcException Reject(ServerCallContext context, Status status)
        {
            GrpcSessionAuth.LogRejected(context, "chat");
            return new RpcException(status);
        }

        /// <summary>The sender's active mute, as last read by the stream's session check.</summary>
        private static Sanction GetActiveMute(Client sender)
        {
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

            Sanction mute = GetActiveMute(sender);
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

            cancellationToken.ThrowIfCancellationRequested();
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
                if (groupMembers != null && (client.CustomerGuid != sender.CustomerGuid || !groupMembers.Contains(client.Name)))
                    continue;

                if (messageType == ChatType.MessageTypeWhisper)
                {
                    bool toSender = string.Equals(client.Name, sender.Name, StringComparison.Ordinal);
                    bool toTarget = string.Equals(client.Name, recipientName, StringComparison.Ordinal);

                    if (!toSender && !toTarget)
                        continue;
                }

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
                Message = text.Length > 2000 ? text.Substring(0, 2000) : text,
                Dropped = dropped
            });
        }
    }
}
