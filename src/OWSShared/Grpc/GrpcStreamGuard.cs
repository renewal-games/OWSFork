using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Grpc.Core;
using Microsoft.Extensions.Logging;
using Serilog;
using MsLogger = Microsoft.Extensions.Logging.ILogger;

namespace OWSShared.Grpc
{
    /// <summary>
    /// Process-wide guard rails for public gRPC stream services (Chat, Party). Bounds the number
    /// of concurrent connections and provides a per-connection message rate limiter so a single
    /// client cannot exhaust memory/CPU or flood broadcasts. Configured via environment so it
    /// applies uniformly without per-service options plumbing.
    /// </summary>
    public static class GrpcStreamGuard
    {
        private static int _currentConnections;

        private static int MaxConnections => EnvInt("OWS_GRPC_MAX_CONNECTIONS", 5000);
        private static int MessagesPerWindow => EnvInt("OWS_GRPC_MSGS_PER_WINDOW", 20);
        private static int RateWindowSeconds => EnvInt("OWS_GRPC_RATE_WINDOW_SECONDS", 5);

        /// <summary>
        /// Attempts to reserve a connection slot. Returns null when the cap is reached; otherwise
        /// returns a lease that must be disposed when the stream ends to release the slot.
        /// </summary>
        public static ConnectionLease TryAcquireConnection()
        {
            if (Interlocked.Increment(ref _currentConnections) > MaxConnections)
            {
                Interlocked.Decrement(ref _currentConnections);
                return null;
            }

            return new ConnectionLease();
        }

        public static MessageRateLimiter CreateMessageRateLimiter()
            => new MessageRateLimiter(MessagesPerWindow, TimeSpan.FromSeconds(RateWindowSeconds));

        private static int EnvInt(string name, int fallback)
        {
            string raw = Environment.GetEnvironmentVariable(name);
            return int.TryParse(raw, out int value) && value > 0 ? value : fallback;
        }

        public sealed class ConnectionLease : IDisposable
        {
            private int _released;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _released, 1) == 0)
                {
                    Interlocked.Decrement(ref _currentConnections);
                }
            }
        }

        /// <summary>
        /// Sliding-window rate limiter for one connection. Not shared between connections, so a
        /// simple lock is cheap. Allow() returns false when the window is full; callers drop the
        /// offending message rather than tearing down the stream.
        /// </summary>
        public sealed class MessageRateLimiter
        {
            private readonly int _capacity;
            private readonly long _windowTicks;
            private readonly Queue<long> _timestamps = new();

            public MessageRateLimiter(int capacity, TimeSpan window)
            {
                _capacity = capacity;
                _windowTicks = window.Ticks;
            }

            public bool Allow()
            {
                long now = DateTime.UtcNow.Ticks;
                long cutoff = now - _windowTicks;

                lock (_timestamps)
                {
                    while (_timestamps.Count > 0 && _timestamps.Peek() < cutoff)
                    {
                        _timestamps.Dequeue();
                    }

                    if (_timestamps.Count >= _capacity)
                    {
                        return false;
                    }

                    _timestamps.Enqueue(now);
                    return true;
                }
            }
        }
    }

    /// <summary>
    /// Reads the session credentials a client sends as gRPC call metadata. Enforcement is on unless
    /// OWS_GRPC_REQUIRE_SESSION_AUTH is explicitly "false". Callers must supply "customerguid" and
    /// "usersessionguid" metadata, and each service checks that they resolve to a live session bound to
    /// the stream's character; a client that sends no session loses the stream. With it off, a stream
    /// speaks as whatever character name the client sends, so it is only for local development.
    /// </summary>
    public static class GrpcSessionAuth
    {
        public const string CustomerGuidHeader = "customerguid";
        public const string UserSessionGuidHeader = "usersessionguid";

        public const string RequireSessionAuthVariable = "OWS_GRPC_REQUIRE_SESSION_AUTH";

        public static bool IsRequired =>
            !string.Equals(Environment.GetEnvironmentVariable(RequireSessionAuthVariable)?.Trim(), "false", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Warns at startup when session auth is off outside Development: any caller can then claim any
        /// character name on the stream.
        /// </summary>
        public static void WarnIfDisabled(MsLogger logger, string service, bool isDevelopment)
        {
            if (!IsRequired && !isDevelopment)
            {
                logger.LogWarning("grpc_session_auth_disabled {Service}: {Variable}=false, so streams accept any character name",
                    service, RequireSessionAuthVariable);
            }
        }

        public static bool TryReadCredentials(ServerCallContext context, out Guid customerGuid, out Guid userSessionGuid)
        {
            customerGuid = ReadGuid(context, CustomerGuidHeader);
            userSessionGuid = ReadGuid(context, UserSessionGuidHeader);
            return customerGuid != Guid.Empty && userSessionGuid != Guid.Empty;
        }

        /// <summary>
        /// Logs a refused stream as grpc_session_rejected, which a Grafana alert counts by Service and Reason.
        /// Reason: no_credentials, the client sent no session (a client bug); invalid_session, the session is unknown,
        /// expired, or another character's, or (chat) its account is banned. Method is the gRPC method, and Cause says which check refused the call
        /// (see <see cref="RejectCause"/>), or "unclassified" when the caller does not say. Session is
        /// <see cref="SessionTag(ServerCallContext)"/>, so one client retrying with a dead session can be told apart from many players.
        /// </summary>
        public static void LogRejected(ServerCallContext context, string service, RejectCause? cause = null)
        {
            string reason = TryReadCredentials(context, out _, out _) ? "invalid_session" : "no_credentials";
            Log.Warning("grpc_session_rejected {Service} {Reason} {Method} {Cause} {Session}",
                service, reason, context.Method, cause.HasValue ? CauseLabel(cause.Value) : "unclassified", SessionTag(context));
        }

        /// <summary>No usable usersessionguid metadata, so there is no session to tag.</summary>
        public const string NoSessionTag = "none";

        /// <summary>
        /// Tags the call's session, returning <see cref="NoSessionTag"/> for a missing or invalid header.
        /// </summary>
        public static string SessionTag(ServerCallContext context) => SessionTag(ReadGuid(context, UserSessionGuidHeader));

        /// <summary>
        /// Log the first 8 hex characters of the SHA-256 of the GUID's "D" form so the same session can be
        /// correlated across services without logging the session GUID (a bearer credential).
        /// </summary>
        public static string SessionTag(Guid userSessionGuid) => SessionHash(userSessionGuid)?.Substring(0, 8) ?? NoSessionTag;

        /// <summary>
        /// The whole SHA-256 that <see cref="SessionTag(Guid)"/> starts, in lowercase hex; null for the empty GUID. For
        /// matching a session's records with each other, where two sessions sharing a 32-bit tag would do harm. No call
        /// accepts it as a session, and the GUID is random, so it cannot be worked out from the hash.
        /// </summary>
        public static string SessionHash(Guid userSessionGuid)
        {
            if (userSessionGuid == Guid.Empty)
            {
                return null;
            }

            byte[] digest = SHA256.HashData(Encoding.ASCII.GetBytes(userSessionGuid.ToString("D")));
            return Convert.ToHexString(digest).ToLowerInvariant();
        }

        /// <summary>Which session check refused a call. Logged as the Cause of grpc_session_rejected.</summary>
        public enum RejectCause
        {
            /// <summary>The customerguid/usersessionguid metadata is missing or not a GUID.</summary>
            NoCredentials,
            /// <summary>The customer GUID in the request body is not the one in the metadata.</summary>
            CustomerMismatch,
            /// <summary>No session matches the metadata: it never existed, was logged out, or has expired.</summary>
            SessionMissingOrExpired,
            /// <summary>
            /// The session is live but its selected character is not the one the request names, or (chat, mid-stream)
            /// no longer the one the stream speaks as.
            /// </summary>
            CharacterMismatch,
            /// <summary>The request body names no acting character (for example a leader action with no party_leader).</summary>
            NoActor,
            /// <summary>The session is live but has no character selected, so chat has no name to speak as.</summary>
            NoSelectedCharacter,
            /// <summary>The session is live but its account is banned (chat, at connect or mid-stream).</summary>
            Banned
        }

        public static string CauseLabel(RejectCause cause) => cause switch
        {
            RejectCause.NoCredentials => "no_credentials",
            RejectCause.CustomerMismatch => "customer_mismatch",
            RejectCause.SessionMissingOrExpired => "session_missing_or_expired",
            RejectCause.CharacterMismatch => "character_mismatch",
            RejectCause.NoActor => "no_actor",
            RejectCause.NoSelectedCharacter => "no_selected_character",
            RejectCause.Banned => "banned",
            _ => "unclassified"
        };

        private static Guid ReadGuid(ServerCallContext context, string headerName)
        {
            Metadata.Entry entry = context.RequestHeaders?
                .FirstOrDefault(h => string.Equals(h.Key, headerName, StringComparison.OrdinalIgnoreCase));

            return entry != null && Guid.TryParse(entry.Value, out Guid value) ? value : Guid.Empty;
        }
    }
}
