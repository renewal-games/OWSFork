using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using OWSCharacterPersistence.Services;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Xunit;

namespace OWSTests.CharacterPersistence
{
    /// <summary>
    /// The revision-less save count has to be visible without one log line per autosave: the first save logs at
    /// once, the rest as one summary per interval.
    /// </summary>
    public class RevisionlessSaveMonitorTests
    {
        private static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

        [Fact]
        public void FirstSaveLogsAtOnceAndLaterOnesAreSummarisedPerInterval()
        {
            var sink = new CapturingSink();
            DateTime now = new DateTime(2026, 11, 13, 12, 0, 0, DateTimeKind.Utc);
            var monitor = new RevisionlessSaveMonitor(new LoggerConfiguration().WriteTo.Sink(sink).CreateLogger(), () => now, Interval);

            monitor.Record(RevisionlessSaveMonitor.Inventory, enforced: false);
            Assert.Single(sink.Events);
            Assert.Equal(LogEventLevel.Warning, sink.Events[0].Level);
            Assert.Equal(1L, Scalar(sink.Events[0], "Count"));

            now += TimeSpan.FromMinutes(1);
            monitor.Record(RevisionlessSaveMonitor.Currency, enforced: false);
            monitor.Record(RevisionlessSaveMonitor.CharacterData, enforced: true);
            Assert.Single(sink.Events);

            now += Interval;
            monitor.Record(RevisionlessSaveMonitor.Inventory, enforced: true);
            Assert.Equal(2, sink.Events.Count);
            LogEvent summary = sink.Events[1];
            Assert.Equal(3L, Scalar(summary, "Count"));
            Assert.Equal(1L, Scalar(summary, "Inventory"));
            Assert.Equal(1L, Scalar(summary, "Currency"));
            Assert.Equal(1L, Scalar(summary, "CharacterData"));
            Assert.Equal(2L, Scalar(summary, "Enforced"));
            Assert.Equal(1L, Scalar(summary, "NotEnforced"));
            Assert.Equal(4L, monitor.Total);
        }

        [Fact]
        public void ThrottledSaveIsReportedByTheTimerFlushWithoutAnotherRevisionlessSave()
        {
            var sink = new CapturingSink();
            DateTime now = new DateTime(2026, 11, 13, 12, 0, 0, DateTimeKind.Utc);
            var monitor = new RevisionlessSaveMonitor(new LoggerConfiguration().WriteTo.Sink(sink).CreateLogger(), () => now, Interval);

            monitor.Record(RevisionlessSaveMonitor.Inventory, enforced: false);
            Assert.Single(sink.Events);

            // A legacy autosave inside the throttle window, then only saves that carry a revision.
            now += TimeSpan.FromMinutes(1);
            monitor.Record(RevisionlessSaveMonitor.Currency, enforced: false);
            monitor.RecordWithRevision();

            now += TimeSpan.FromMinutes(1);
            monitor.Flush();
            Assert.Single(sink.Events);

            now += Interval;
            monitor.Flush();
            Assert.Equal(2, sink.Events.Count);
            LogEvent summary = sink.Events[1];
            Assert.Equal(LogEventLevel.Warning, summary.Level);
            Assert.StartsWith("economy_revisionless_saves", summary.MessageTemplate.Text);
            Assert.Equal(1L, Scalar(summary, "Count"));
            Assert.Equal(1L, Scalar(summary, "Currency"));
            Assert.Equal(1L, Scalar(summary, "WithRevision"));
        }

        [Fact]
        public void WindowWithOnlyRevisionBearingSavesLogsOkAndEmptyWindowsLogNothing()
        {
            var sink = new CapturingSink();
            DateTime now = new DateTime(2026, 11, 13, 12, 0, 0, DateTimeKind.Utc);
            var monitor = new RevisionlessSaveMonitor(new LoggerConfiguration().WriteTo.Sink(sink).CreateLogger(), () => now, Interval);

            // No saves at all: nothing to report either way.
            now += Interval;
            monitor.Flush();
            Assert.Empty(sink.Events);

            monitor.RecordWithRevision();
            monitor.RecordWithRevision();
            monitor.RecordWithRevision();
            monitor.Flush();
            Assert.Empty(sink.Events);

            now += Interval;
            monitor.Flush();
            LogEvent ok = Assert.Single(sink.Events);
            Assert.Equal(LogEventLevel.Information, ok.Level);
            Assert.StartsWith("economy_revision_saves_ok", ok.MessageTemplate.Text);
            Assert.Equal(3L, Scalar(ok, "WithRevision"));
            Assert.Equal(3L, monitor.TotalWithRevision);
            Assert.Equal(0L, monitor.Total);

            // The zone servers go quiet: later windows add no line, so "ok" is never repeated without saves behind it.
            now += Interval;
            monitor.Flush();
            now += Interval;
            monitor.Flush();
            Assert.Single(sink.Events);
        }

        [Fact]
        public async Task WorkerStopPublishesCountsTheIntervalHasNotReachedYet()
        {
            var sink = new CapturingSink();
            DateTime now = new DateTime(2026, 11, 13, 12, 0, 0, DateTimeKind.Utc);
            var monitor = new RevisionlessSaveMonitor(new LoggerConfiguration().WriteTo.Sink(sink).CreateLogger(), () => now, Interval);
            var worker = new RevisionlessSaveFlushWorker(monitor);
            await worker.StartAsync(CancellationToken.None);

            monitor.Record(RevisionlessSaveMonitor.Inventory, enforced: false);
            now += TimeSpan.FromMinutes(1);
            monitor.Record(RevisionlessSaveMonitor.CharacterData, enforced: false);
            Assert.Single(sink.Events);

            await worker.StopAsync(CancellationToken.None);
            Assert.Equal(2, sink.Events.Count);
            Assert.Equal(1L, Scalar(sink.Events[1], "CharacterData"));
        }

        private static object Scalar(LogEvent logEvent, string property) =>
            ((ScalarValue)logEvent.Properties[property]).Value;

        private sealed class CapturingSink : ILogEventSink
        {
            public readonly List<LogEvent> Events = new List<LogEvent>();
            public void Emit(LogEvent logEvent) => Events.Add(logEvent);
        }
    }
}
