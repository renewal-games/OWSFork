using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using Npgsql;
using OWSData.Repositories.Implementations.Postgres;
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

        // The chat process's Npgsql pool size, or null when it is unknown or unpooled. Set at startup.
        private static int? _databasePoolSize;

        /// <summary>
        /// Database connections kept out of reach of session lookups, for what established streams query:
        /// sanctions, group membership, the chat log and the periodic session and ban recheck.
        /// </summary>
        internal const int ConnectionsReservedForStreams = 2;

        internal static int Setting(string name, int fallback) =>
            int.TryParse(Environment.GetEnvironmentVariable(name), out int value) && value > 0 ? value : fallback;

        /// <summary>How long a stream may take to authenticate, and then to send its first frame.</summary>
        internal static TimeSpan HandshakeTimeout => TimeSpan.FromSeconds(Setting("OWS_CHAT_HANDSHAKE_TIMEOUT_SECONDS", 10));

        /// <summary>
        /// Records the chat process's database pool size (as <see cref="PostgresConnectionString.WithPoolDefaults"/>
        /// sets it) so the session-lookup caps fit inside it. Null, empty or Pooling=false clears it.
        /// </summary>
        internal static void UseDatabasePool(string connectionString)
        {
            int? size = null;
            if (!string.IsNullOrWhiteSpace(connectionString))
            {
                var builder = new NpgsqlConnectionStringBuilder(PostgresConnectionString.WithPoolDefaults(connectionString));
                if (builder.Pooling)
                    size = builder.MaxPoolSize;
            }
            _databasePoolSize = size;
        }

        /// <summary>
        /// Session lookups allowed at once. Each reads the session and then the account's ban, holding one pooled
        /// connection at a time, so with a known pool this is at most the pool less
        /// <see cref="ConnectionsReservedForStreams"/>: lookups alone never make another query wait for a connection.
        /// </summary>
        internal static int MaxPendingSessionLookups
        {
            get
            {
                int configured = Setting("OWS_CHAT_MAX_PENDING_SESSION_LOOKUPS", 128);
                return _databasePoolSize is int pool
                    ? Math.Min(configured, Math.Max(1, pool - ConnectionsReservedForStreams))
                    : configured;
            }
        }

        /// <summary>
        /// Session lookups allowed at once from one address: never all of <see cref="MaxPendingSessionLookups"/>
        /// (unless that is 1), so stalled lookups from one address leave another address room to authenticate.
        /// </summary>
        internal static int MaxPendingSessionLookupsPerAddress =>
            Math.Min(Setting("OWS_CHAT_MAX_PENDING_SESSION_LOOKUPS_PER_IP", 8), Math.Max(1, MaxPendingSessionLookups - 1));

        /// <summary>
        /// Reserves a slot for one session lookup (and the ban read that follows it) from <paramref name="peer"/>, or
        /// returns null when too many are running, overall or from that address. This is the only allowance a stream holds before it
        /// authenticates; lookups are counted apart from admitted streams, so lookups that stall take neither
        /// the global stream slots nor the address's stream slots. The caller holds the slot until the queries
        /// themselves finish, not just until its call ends: an address that drops its calls while their queries
        /// are still running keeps those slots, so it cannot take the whole lookup pool from other addresses.
        /// </summary>
        internal static IDisposable TryBeginSessionLookup(string peer)
        {
            string key = AddressKey(peer);
            lock (PendingLookupsByAddress)
            {
                int fromAddress = PendingLookupsByAddress.GetValueOrDefault(key);
                if (fromAddress >= MaxPendingSessionLookupsPerAddress ||
                    _pendingSessionLookups >= MaxPendingSessionLookups)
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

        private static int MaxStreamsPerAddress => Setting("OWS_CHAT_MAX_STREAMS_PER_IP", 32);

        /// <summary>
        /// Admits an authenticated stream from <paramref name="peer"/>: one account slot, one address slot and
        /// one global stream slot, all owned by the returned lease. When the account is at its cap, the oldest
        /// stream is replaced and the new stream inherits its global slot, and its address slot too when both
        /// come from the same address, so an account can reconnect while the global pool or its address is
        /// full. Returns null, replacing nothing, when the stream needs a fresh address slot or global slot and
        /// none is free.
        /// </summary>
        internal static Lease TryAdmitUser(Guid user, string peer, Action evict)
        {
            string addressKey = AddressKey(peer);
            return Users.Acquire(user, Math.Min(2, Setting("OWS_CHAT_MAX_STREAMS_PER_USER", 2)), retainBudget: true, evict,
                oldest =>
                {
                    // Runs under the account registry's lock, with the oldest stream (if replaced) still listed,
                    // so its disposal has not run and both of its slots are still there to take.
                    Lease address = oldest != null && oldest.AddressKey == addressKey ? oldest.TakeAddress() : null;
                    address ??= Addresses.Acquire(addressKey, MaxStreamsPerAddress, retainBudget: false);
                    if (address == null)
                        return null;
                    GrpcStreamGuard.ConnectionLease connection = oldest?.TakeConnection() ?? GrpcStreamGuard.TryAcquireConnection();
                    if (connection == null)
                    {
                        address.Dispose();
                        return null;
                    }
                    return new Slots(addressKey, address, connection);
                });
        }

        /// <summary>An address slot for a stream with no account (session auth disabled).</summary>
        internal static Lease TryAcquireAddress(string peer) =>
            Addresses.Acquire(AddressKey(peer), MaxStreamsPerAddress, retainBudget: false);

        private static string AddressKey(string peer)
        {
            // gRPC peers are ipv4:address:port or ipv6:[address]:port. Never key by port.
            int start = peer?.IndexOf(':') ?? -1;
            int end = peer?.LastIndexOf(':') ?? -1;
            string host = start >= 0 && end > start ? peer.Substring(start + 1, end - start - 1).Trim('[', ']') : "unknown";
            return IPAddress.TryParse(host, out var address) ? address.MapToIPv6().ToString() : "unknown";
        }

        /// <summary>The address and global slots an account lease owns.</summary>
        internal sealed record Slots(string AddressKey, Lease Address, GrpcStreamGuard.ConnectionLease Connection);

        internal sealed class Lease : IDisposable
        {
            private Action _release;
            private readonly Action _evict;
            private Lease _address;
            private GrpcStreamGuard.ConnectionLease _connection;
            internal GrpcStreamGuard.MessageRateLimiter RateLimiter { get; }

            /// <summary>
            /// Held around each database query an account's messages need, so all its streams together run one at a
            /// time. A replaced stream's query holds it until the query itself ends, so replacing streams can't pile
            /// queries up in the database.
            /// </summary>
            internal SemaphoreSlim QuerySlot { get; }
            internal string AddressKey { get; }
            internal Lease(Action release, GrpcStreamGuard.MessageRateLimiter limiter, SemaphoreSlim querySlot = null,
                Action evict = null, Slots slots = null)
            {
                _release = release;
                RateLimiter = limiter;
                QuerySlot = querySlot;
                _evict = evict;
                AddressKey = slots?.AddressKey;
                _address = slots?.Address;
                _connection = slots?.Connection;
            }
            public void Dispose()
            {
                // Leave the registry first: once this node is gone, no replacement can take its slots.
                Interlocked.Exchange(ref _release, null)?.Invoke();
                Interlocked.Exchange(ref _address, null)?.Dispose();
                Interlocked.Exchange(ref _connection, null)?.Dispose();
            }
            internal Lease TakeAddress() => Interlocked.Exchange(ref _address, null);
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
                internal readonly SemaphoreSlim QuerySlot = new(1, 1);
                internal Entry() => Limiter = new GrpcStreamGuard.MessageRateLimiter(Setting("OWS_GRPC_MSGS_PER_WINDOW", 20), Window);
            }
            private readonly Dictionary<TKey, Entry> _entries = new();
            private DateTime _nextSweep;

            /// <summary>
            /// Takes a slot for <paramref name="key"/>, replacing its oldest stream when it is at
            /// <paramref name="cap"/> and <paramref name="evict"/> is given. <paramref name="takeSlots"/> gets the
            /// stream being replaced (or null) and returns the slots the new lease will own, or null to refuse,
            /// in which case nothing is replaced. It runs under this registry's lock.
            /// </summary>
            internal Lease Acquire(TKey key, int cap, bool retainBudget, Action evict = null,
                Func<Lease, Slots> takeSlots = null)
            {
                Lease oldest = null;
                Lease admitted;
                lock (_entries)
                {
                    var now = DateTime.UtcNow;
                    if (now >= _nextSweep)
                    {
                        // An entry whose query is still running stays, or a new stream would get a second query slot.
                        foreach (var expired in _entries.Where(e => e.Value.Streams.Count == 0 && e.Value.RetainUntil <= now
                            && e.Value.QuerySlot.CurrentCount > 0).Select(e => e.Key).ToArray())
                            _entries.Remove(expired);
                        _nextSweep = now.AddSeconds(1);
                    }
                    if (!_entries.TryGetValue(key, out var entry))
                        _entries.Add(key, entry = new Entry());

                    bool replace = entry.Streams.Count >= cap;
                    if (replace && evict == null)
                        return null;

                    Slots slots = null;
                    if (takeSlots != null)
                    {
                        slots = takeSlots(replace ? entry.Streams.First.Value : null);
                        if (slots == null)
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
                    }, entry.Limiter, entry.QuerySlot, evict, slots);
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
