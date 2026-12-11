using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Serilog;

namespace OWSCharacterPersistence.Services
{
    /// <summary>
    /// Publishes RevisionlessSaveMonitor.Shared's counts on a timer and once more at shutdown. Without it a window's
    /// counts were only written when a later revision-less save arrived, so the last ones before the zone servers went
    /// quiet, or before they switched to sending ExpectedRevision, were never reported.
    /// </summary>
    public class RevisionlessSaveFlushWorker : BackgroundService
    {
        private static readonly TimeSpan Tick = TimeSpan.FromMinutes(1);

        private readonly RevisionlessSaveMonitor monitor;

        public RevisionlessSaveFlushWorker(RevisionlessSaveMonitor monitor)
        {
            this.monitor = monitor;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            try
            {
                while (!stoppingToken.IsCancellationRequested)
                {
                    await Task.Delay(Tick, stoppingToken);
                    try
                    {
                        monitor.Flush();
                    }
                    catch (Exception ex)
                    {
                        Log.Error(ex, "economy_revisionless_saves flush failed");
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
        }

        public override async Task StopAsync(CancellationToken cancellationToken)
        {
            await base.StopAsync(cancellationToken);
            monitor.Flush(force: true);
        }
    }
}
