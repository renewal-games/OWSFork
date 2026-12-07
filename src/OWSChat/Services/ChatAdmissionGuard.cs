using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using OWSShared.Grpc;

namespace OWSChat.Service
{
    /// <summary>Process-wide chat admission and budgets, shared by all service instances.</summary>
    internal static class ChatAdmissionGuard
    {
        private static readonly Registry<Guid> Users = new();
        private static readonly Registry<string> Addresses = new();
        private static readonly Dictionary<string, int> PendingLookupsByAddress = new();
        private static int _pendingSessionLookups;

        internal static int Setting(string name, int fallback) =>
            int.TryParse(Environment.GetEnvironmentVariable(name), out int value) && value > 0 ? value : fallback;

        /// <summary>How long a stream may take to authenticate, and then to send its first frame.</summary>
        internal static TimeSpan HandshakeTimeout => TimeSpan.FromSeconds(Setting("OWS_CHAT_HANDSHAKE_TIMEOUT_SECONDS", 10));

        /// <summary>
        /// Reserves a slot for one session lookup from <paramref name="peer"/>, or returns null when too many
        /// are running, overall or from that address. Lookups are counted apart from admitted streams, so
        /// lookups that stall cannot take the global stream slots. The caller holds the slot until the query
        /// itself finishes, not just until its call ends: an address that drops its calls while their queries
        /// are still running keeps those slots, so it cannot take the whole lookup pool from other addresses.
        /// </summary>
        internal static IDisposable TryBeginSessionLookup(string peer)
        {
            string key = AddressKey(peer);
            lock (PendingLookupsByAddress)
            {
                int fromAddress = PendingLookupsByAddress.GetValueOrDefault(key);
                if (fromAddress >=Setting("OWS_CHAT_MAX_PENDING_SESSION_LOOKUPS_PER_IP", 8) ||
                    _pendingSessionLookups >= Setting("OWS_CHAT_MAX_PENDING_SESSION_LOOKUPS", 128))
                    return null;
                PendingLookupsByAddress[key] = fromAddress + 1;
                _pendingSessionLookups++;
            }
            return new Lease(() =>
            {
                lock (PendingLookupsByAddress)
                {
                    _pendingSessionLookups--;
                    if (--PendingLookupsByAddress[key] == 0)
                        PendingLookupsByAddress.Remove(key);
                }
            }, null);
        }

        /// <summary>
        /// Admits an authenticated stream: one account slot plus one global stream slot, which the lease owns.
        /// When the account is at its cap, the oldest stream is replaced and its global slot passes to the
        /// new stream, so an account can reconnect even while the global pool is full. Returns null only when
        /// the account has no stream to replace and the global pool is full.
        /// </summary>
        internal static Lease TryAdmitUser(Guid user, Action evict) => Users.Acquire(user,
            Math.Min(2, Setting("OWS_CHAT_MAX_STREAMS_PER_USER", 2)), retainBudget: true, evict, GrpcStreamGuard.TryAcquireConnection);

        internal static Lease TryAcquireAddress(string peer) =>
            Addresses.Acquire(AddressKey(peer), Setting("OWS_CHAT_MAX_STREAMS_PER_IP", 32), retainBudget: false);

        private static string AddressKey(string peer)
        {
            // gRPC peers are ipv4:address:port or ipv6:[address]:port. Never key by port.
            int start = peer?.IndexOf(':') ?? -1;
            int end = peer?.LastIndexOf(':') ?? -1;
            string host = start >= 0 && end > start ? peer.Substring(start + 1, end - start - 1).Trim('[', ']') : "unknown";
            return IPAddress.TryParse(host, out var address) ? address.MapToIPv6().ToString() : "unknown";
        }

        internal sealed class Lease : IDisposable
        {
            private Action _release;
            private readonly Action _evict;
            private GrpcStreamGuard.ConnectionLease _connection;
            internal GrpcStreamGuard.MessageRateLimiter RateLimiter { get; }
            internal Lease(Action release, GrpcStreamGuard.MessageRateLimiter limiter, Action evict = null,
                GrpcStreamGuard.ConnectionLease connection = null)
            {
                _release = release;
                RateLimiter = limiter;
                _evict = evict;
                _connection = connection;
            }
            public void Dispose()
            {
                // Leave the registry first: once this node is gone, no replacement can take the connection.
                Interlocked.Exchange(ref _release, null)?.Invoke();
                Interlocked.Exchange(ref _connection, null)?.Dispose();
            }
            internal GrpcStreamGuard.ConnectionLease TakeConnection() => Interlocked.Exchange(ref _connection, null);
            internal void Evict() => _evict?.Invoke();
        }

        private sealed class Registry<TKey>
        {
            private sealed class Entry
            {
                internal readonly LinkedList<Lease> Streams = new();
                internal DateTime RetainUntil;
                internal readonly TimeSpan Window = TimeSpan.FromSeconds(Setting("OWS_GRPC_RATE_WINDOW_SECONDS", 5));
                internal readonly GrpcStreamGuard.MessageRateLimiter Limiter;
                internal Entry() => Limiter = new GrpcStreamGuard.MessageRateLimiter(Setting("OWS_GRPC_MSGS_PER_WINDOW", 20), Window);
            }
            private readonly Dictionary<TKey, Entry> _entries = new();
            private DateTime _nextSweep;

            internal Lease Acquire(TKey key, int cap, bool retainBudget, Action evict = null,
                Func<GrpcStreamGuard.ConnectionLease> acquireConnection = null)
            {
                Lease oldest = null;
                Lease admitted;
                lock (_entries)
                {
                    var now = DateTime.UtcNow;
                    if (now >= _nextSweep)
                    {
                        foreach (var expired in _entries.Where(e => e.Value.Streams.Count == 0 && e.Value.RetainUntil <= now).Select(e => e.Key).ToArray())
                            _entries.Remove(expired);
                        _nextSweep = now.AddSeconds(1);
                    }
                    if (!_entries.TryGetValue(key, out var entry))
                        _entries.Add(key, entry = new Entry());

                    bool replace = entry.Streams.Count >= cap;
                    if (replace && evict == null)
                        return null;

                    // A replacement inherits the oldest stream's global slot. The oldest node is still listed,
                    // so its own disposal has not run and the slot is still there to take.
                    GrpcStreamGuard.ConnectionLease connection = null;
                    if (acquireConnection != null)
                    {
                        connection = replace ? entry.Streams.First.Value.TakeConnection() : null;
                        connection ??= acquireConnection();
                        if (connection == null)
                            return null;
                    }
                    if (replace)
                    {
                        oldest = entry.Streams.First.Value;
                        entry.Streams.RemoveFirst();
                    }

                    LinkedListNode<Lease> node = null;
                    admitted = new Lease(() =>
                    {
                        lock (_entries)
                        {
                            // Eviction may have removed this node while normal disposal was pending.
                            if (node.List == null) return;
                            entry.Streams.Remove(node);
                            if (entry.Streams.Count == 0)
                            {
                                if (retainBudget)
                                    entry.RetainUntil = DateTime.UtcNow.Add(entry.Window);
                                else
                                    _entries.Remove(key);
                            }
                        }
                    }, entry.Limiter, evict, connection);
                    node = entry.Streams.AddLast(admitted);
                }
                // Cancellation callbacks and ordinary disposal may re-enter chat cleanup.
                // Run them outside the registry lock after atomically replacing the oldest node.
                oldest?.Dispose();
                oldest?.Evict();
                return admitted;
            }
        }
    }
}
