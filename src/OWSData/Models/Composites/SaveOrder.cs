using System;
using System.Threading;

namespace OWSData.Models.Composites
{
    /// <summary>
    /// Where a stats, quests or abilities save falls in its owner token's save order (issue #247). The character row
    /// lock orders the writes but not the snapshots, so each key keeps the order of the save that last wrote it and an
    /// earlier save that reaches the lock late leaves it alone. See PostgresQueries.SaveOrderSet.
    /// </summary>
    public sealed class SaveOrder
    {
        public SaveOrder(long? sequence, DateTime receivedAt) : this(sequence, receivedAt, false) { }

        internal SaveOrder(long? sequence, DateTime receivedAt, bool sequenced)
        {
            Sequence = sequence > 0 ? sequence : null;
            ReceivedAt = receivedAt;
            Sequenced = sequenced;
        }

        /// <summary>
        /// True when the save's owner token was claimed with SequencedSaves, so <see cref="Sequence"/> alone orders it.
        /// Only the repository knows that and sets it.
        /// </summary>
        public bool Sequenced { get; }

        /// <summary>
        /// The caller's own number for the snapshot, taken when it was built and reused on a retry. Null when the caller
        /// sends none (or 0). It decides the order of a token claimed with SequencedSaves; the repository drops it for any
        /// other token, whose saves are ordered by <see cref="ReceivedAt"/>, except that two of its combined saves or
        /// reward claims are ordered by their SaveSeq, which the repository puts here.
        /// </summary>
        public long? Sequence { get; }

        /// <summary>
        /// When this service received the save, from <see cref="SaveClock"/>. Orders the saves of a token that does not
        /// send <see cref="Sequence"/>: an earlier request held up on its way to the character row lock (connection pool,
        /// owner check, lock wait) cannot overwrite a later one that got there first.
        /// </summary>
        public DateTime ReceivedAt { get; }

        /// <summary>
        /// This save, counted as received before every other. For a combined save whose SaveSeq is below one its token has
        /// already stored: it arrived out of order, so its receipt time cannot make it newer than a save without a number.
        /// Postgres stores it as -infinity, so any later save without a number replaces what it writes.
        /// </summary>
        internal SaveOrder AsReceivedFirst() => new SaveOrder(Sequence, DateTime.SpecifyKind(DateTime.MinValue, DateTimeKind.Utc), Sequenced);

        /// <summary>A save stamped now, for callers that have no earlier receipt time.</summary>
        public static SaveOrder Now(long? sequence = null) => new SaveOrder(sequence, SaveClock.Next());
    }

    /// <summary>
    /// Receipt stamps for <see cref="SaveOrder"/>: UTC, whole microseconds (what a Postgres timestamptz keeps), and
    /// strictly increasing within the process even if the system clock steps back. CharacterPersistence runs as one
    /// process, so stamps from different requests compare.
    /// </summary>
    public static class SaveClock
    {
        private const long TicksPerMicrosecond = TimeSpan.TicksPerMillisecond / 1000;
        private static long _last;

        public static DateTime Next()
        {
            while (true)
            {
                long last = Interlocked.Read(ref _last);
                long now = DateTime.UtcNow.Ticks / TicksPerMicrosecond * TicksPerMicrosecond;
                long next = Math.Max(now, last + TicksPerMicrosecond);
                if (Interlocked.CompareExchange(ref _last, next, last) == last)
                {
                    return new DateTime(next, DateTimeKind.Utc);
                }
            }
        }
    }
}
