using System;
using System.Collections.Generic;
using System.Linq;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Xunit;

namespace OWSTests.Grpc
{
    /// <summary>
    /// Captures session events from the static Serilog logger.
    /// Safe only inside the non-parallel session-auth collection.
    /// </summary>
    internal sealed class RejectionLog : ILogEventSink, IDisposable
    {
        private readonly ILogger _previous = Log.Logger;
        private readonly List<LogEvent> _events = new List<LogEvent>();

        public RejectionLog()
        {
            Log.Logger = new LoggerConfiguration().MinimumLevel.Verbose().WriteTo.Sink(this).CreateLogger();
        }

        public IReadOnlyList<LogEvent> Events
        {
            get
            {
                lock (_events)
                {
                    return _events.ToArray();
                }
            }
        }

        public IReadOnlyList<LogEvent> Rejections =>
            Events.Where(e => e.MessageTemplate.Text.StartsWith("grpc_session_rejected", StringComparison.Ordinal)).ToArray();

        public void Emit(LogEvent logEvent)
        {
            lock (_events)
            {
                _events.Add(logEvent);
            }
        }

        public LogEvent AssertSingle(string service, string reason, string method, string cause)
        {
            LogEvent rejection = Assert.Single(Rejections);
            Assert.Equal(LogEventLevel.Warning, rejection.Level);
            Assert.Equal(service, Property(rejection, "Service"));
            Assert.Equal(reason, Property(rejection, "Reason"));
            Assert.Equal(method, Property(rejection, "Method"));
            Assert.Equal(cause, Property(rejection, "Cause"));
            return rejection;
        }

        public static object Property(LogEvent logEvent, string name)
        {
            Assert.True(logEvent.Properties.TryGetValue(name, out LogEventPropertyValue value), $"Missing log property {name}.");
            return Assert.IsType<ScalarValue>(value).Value;
        }

        public void Dispose()
        {
            Log.Logger = _previous;
        }
    }
}
