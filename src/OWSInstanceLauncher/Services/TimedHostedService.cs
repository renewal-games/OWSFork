using Microsoft.Extensions.Hosting;
using System;
using System.Threading;
using System.Threading.Tasks;
using SimpleInjector.Lifestyles;
using Serilog;


namespace OWSInstanceLauncher.Services
{
    public class TimedHostedService<TService> : IHostedService, IDisposable where TService : class
    {
        private readonly SimpleInjector.Container container;
        private readonly Settings settings;
        //private readonly ILogger logger;
        private readonly Timer timer;
        //Idle while no callback is running the action; Running while one is, so overlapping ticks skip; Done once a
        //run-once job has finished, so every later tick skips for good.
        private const int Idle = 0;
        private const int Running = 1;
        private const int Done = 2;
        private int running;

        public TimedHostedService(SimpleInjector.Container container, Settings settings/*, ILogger logger*/)
        {
            this.container = container;
            this.settings = settings;
            //this.logger = logger;
            this.timer = new Timer(callback: _ => this.DoWork());
        }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            // Verify that TService can be resolved
            this.container.GetRegistration(typeof(TService), true);
            // Start the timer
            this.timer.Change(dueTime: TimeSpan.Zero, period: this.settings.Interval);
            return Task.CompletedTask;
        }

        //Internal so tests can deliver a tick directly, such as the one a timer queued before it was stopped.
        internal void DoWork()
        {
            //The timer starts a new callback every period even while the last one is still running, and the jobs are
            //singletons with unsynchronized state (e.g. the health monitor's orphan miss counts). A tick that arrives
            //while a run is in progress is skipped; the next tick after the run finishes runs normally.
            int state = Interlocked.CompareExchange(ref this.running, Running, Idle);
            if (state == Done)
            {
                return;
            }
            if (state != Idle)
            {
                Log.Warning("{Job} is still running from an earlier tick; skipping this tick.", typeof(TService).Name);
                return;
            }

            int after = Idle;
            try
            {
                using (AsyncScopedLifestyle.BeginScope(this.container))
                {
                    var service = this.container.GetInstance<TService>();
                    this.settings.Action(service);
                    if (settings.RunOnce)
                    {
                        //Stopping the timer does not recall a tick it has already queued to the thread pool, and that tick
                        //can start after this run releases the guard. Done keeps it from running the job a second time.
                        after = Done;
                        this.timer.Change(Timeout.Infinite, 0);
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "{Job} failed: {Message}", typeof(TService).Name, ex.Message);
            }
            finally
            {
                Volatile.Write(ref this.running, after);
            }
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            this.timer.Change(Timeout.Infinite, 0);
            return Task.CompletedTask;
        }

        //public void Dispose() => this.timer.Dispose();

        public void Dispose()
        {
            try
            {
                using (AsyncScopedLifestyle.BeginScope(this.container))
                {
                    var service = this.container.GetInstance<TService>();
                    this.settings.Dispose(service);
                }
            }
            catch (Exception ex)
            {
                //this.logger.LogError(ex, ex.Message);
            }

            this.timer.Dispose();
        }

        public class Settings
        {
            public readonly TimeSpan Interval;
            public readonly bool RunOnce;
            public readonly Action<TService> Action;
            public readonly Action<TService> Dispose;

            public Settings(TimeSpan interval, bool runOnce, Action<TService> action, Action<TService> dispose)
            {
                this.Interval = interval;
                this.RunOnce = runOnce;
                this.Action = action;
                this.Dispose = dispose;
            }
        }
    }
}
