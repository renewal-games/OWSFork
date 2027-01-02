using System;
using Serilog;

namespace OWSCharacterPersistence.Services
{
    /// <summary>
    /// Counts submitted bag and wallet saves by whether they carry ExpectedRevision, before the repository decides
    /// what happens to them (one can still be superseded by a newer SaveSeq or fail the owner check). With
    /// EconomyOptions.RequireExpectedRevision off, one without it is stored last-write-wins and can put back
    /// items or gold a shop transaction just took (docs/mvp-hardening-spec.md item 2). The flag can only go on once
    /// the zone server stops sending them, so this makes that visible: the first revision-less save logs at once,
    /// then every interval one summary of the window. A window with revision-less saves logs the
    /// economy_revisionless_saves warning; a window with only revision-bearing saves logs economy_revision_saves_ok,
    /// so "the zone server now sends revisions" is a line that appears, not a warning that is merely absent. A window
    /// with no saves at all logs nothing, because it shows nothing either way.
    /// RevisionlessSaveFlushWorker calls <see cref="Flush"/> on a timer, so a window is reported even when no
    /// further save arrives after it.
    /// </summary>
    public sealed class RevisionlessSaveMonitor
    {
        public const string Inventory = "inventory";
        public const string Currency = "currency";
        public const string CharacterData = "characterData";

        public static readonly TimeSpan DefaultInterval = TimeSpan.FromMinutes(5);

        // Used by the API and flushed by RevisionlessSaveFlushWorker. Tests build their own so counts do not leak
        // between them.
        public static readonly RevisionlessSaveMonitor Shared = new RevisionlessSaveMonitor();

        private readonly ILogger logger;
        private readonly Func<DateTime> utcNow;
        private readonly TimeSpan interval;
        private readonly object gate = new object();

        // Start of the current window: the last report, or the first save seen.
        private DateTime? windowStartUtc;
        private long total;
        private long totalWithRevision;
        private long inventory;
        private long currency;
        private long characterData;
        private long enforced;
        private long withRevision;

        // logger null = the process-wide Serilog logger, resolved when a line is written so the one Program
        // configures is used rather than whatever was current when this was built.
        public RevisionlessSaveMonitor(ILogger logger = null, Func<DateTime> utcNow = null, TimeSpan? interval = null)
        {
            this.logger = logger;
            this.utcNow = utcNow ?? (() => DateTime.UtcNow);
            this.interval = interval ?? DefaultInterval;
        }

        public TimeSpan Interval => interval;

        // Every revision-less save since the process started.
        public long Total
        {
            get { lock (gate) { return total; } }
        }

        // Every save that carried ExpectedRevision since the process started.
        public long TotalWithRevision
        {
            get { lock (gate) { return totalWithRevision; } }
        }

        // A save that omitted ExpectedRevision. save is one of Inventory, Currency or CharacterData.
        // enforced = RequireExpectedRevision was on when it arrived. This is not the outcome: it is counted before the
        // repository runs.
        public void Record(string save, bool enforced)
        {
            Summary summary;
            lock (gate)
            {
                total++;
                switch (save)
                {
                    case Inventory: inventory++; break;
                    case Currency: currency++; break;
                    default: characterData++; break;
                }
                if (enforced) this.enforced++;

                DateTime now = utcNow();
                windowStartUtc ??= now;
                // The process's first revision-less save is reported at once; after that, once per interval.
                if (total > 1 && now - windowStartUtc.Value < interval)
                {
                    return;
                }
                summary = TakeWindow(now);
            }

            Write(summary);
        }

        // A save that carried ExpectedRevision. Only counted: it is reported with the next window.
        public void RecordWithRevision()
        {
            lock (gate)
            {
                totalWithRevision++;
                withRevision++;
                windowStartUtc ??= utcNow();
            }
        }

        // Reports the current window if it is at least one interval old (or force) and saw any save. Called on a
        // timer and at shutdown, so counts never wait on the next revision-less save to be published.
        public void Flush(bool force = false)
        {
            Summary summary;
            lock (gate)
            {
                if (!windowStartUtc.HasValue)
                {
                    return;
                }
                DateTime now = utcNow();
                if (!force && now - windowStartUtc.Value < interval)
                {
                    return;
                }
                if (inventory + currency + characterData + withRevision == 0)
                {
                    // Nothing happened: restart the window without a line, so the next one covers its own interval.
                    windowStartUtc = null;
                    return;
                }
                summary = TakeWindow(now);
            }

            Write(summary);
        }

        // Caller holds gate.
        private Summary TakeWindow(DateTime now)
        {
            var summary = new Summary
            {
                WindowSeconds = (now - windowStartUtc.Value).TotalSeconds,
                Inventory = inventory,
                Currency = currency,
                CharacterData = characterData,
                Enforced = enforced,
                WithRevision = withRevision
            };
            inventory = currency = characterData = enforced = withRevision = 0;
            windowStartUtc = now;
            return summary;
        }

        private void Write(Summary s)
        {
            ILogger log = logger ?? Log.Logger;
            long count = s.Inventory + s.Currency + s.CharacterData;
            if (count > 0)
            {
                log.Warning(
                    "economy_revisionless_saves {Count} revision-less submissions received in {WindowSeconds:0}s (inventory {Inventory}, " +
                    "currency {Currency}, characterData {CharacterData}): {Enforced} with RequireExpectedRevision on, {NotEnforced} with it off; " +
                    "{WithRevision} submissions carried ExpectedRevision. With it off, such a save can overwrite a committed shop transaction. " +
                    "Before turning it on, see docs/mvp-hardening-spec.md item 2.",
                    count, s.WindowSeconds, s.Inventory, s.Currency, s.CharacterData, s.Enforced, count - s.Enforced, s.WithRevision);
            }
            else
            {
                log.Information(
                    "economy_revision_saves_ok {WithRevision} submissions carried ExpectedRevision in {WindowSeconds:0}s and none omitted it.",
                    s.WithRevision, s.WindowSeconds);
            }
        }

        private struct Summary
        {
            public double WindowSeconds;
            public long Inventory;
            public long Currency;
            public long CharacterData;
            public long Enforced;
            public long WithRevision;
        }
    }
}
