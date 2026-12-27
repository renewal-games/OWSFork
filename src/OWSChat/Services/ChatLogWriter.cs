using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using OWSData.Models.Composites;
using OWSData.Repositories.Interfaces;
using Serilog;

namespace OWSChat.Service
{
    /// <summary>
    /// Writes ChatLog off the send path: messages queue in memory and go to the database in batches every 2 s. A full
    /// queue drops the oldest lines rather than slowing chat down. A batch that fails on a connection problem is retried
    /// twice, and stopping the host writes what is still queued.
    /// </summary>
    public sealed class ChatLogWriter : IHostedService
    {
        private const int BatchSize = 500;

        private static readonly TimeSpan BatchInterval = TimeSpan.FromSeconds(2);
        private static readonly TimeSpan[] RetryDelays = { TimeSpan.FromMilliseconds(250), TimeSpan.FromSeconds(1) };

        // Docker kills the container 10 s after SIGTERM. Kestrel stops first and waits for open chat streams, which only
        // end when the player leaves, so it uses up HostShutdownTimeout and then takes up to 1 s to abort them. The
        // drain starts after that.
        private static readonly TimeSpan HostShutdownTimeout = TimeSpan.FromSeconds(4);
        private static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(3);

        private readonly Channel<ChatLogEntry> _queue = Channel.CreateBounded<ChatLogEntry>(new BoundedChannelOptions(10000)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropOldest
        });

        private readonly IChatLogRepository _repository;
        private readonly CancellationTokenSource _stopping = new();
        private Task _worker = Task.CompletedTask;
        private volatile int _writing;

        public ChatLogWriter(IChatLogRepository repository)
        {
            _repository = repository;
        }

        /// <summary>Leaves time for the drain before Docker kills the container; Program.cs and the tests both apply this.</summary>
        public static void ConfigureShutdown(HostOptions options)
        {
            options.ShutdownTimeout = HostShutdownTimeout;
        }

        public void Enqueue(ChatLogEntry entry)
        {
            _queue.Writer.TryWrite(entry);
        }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            _worker = Task.Run(RunAsync, CancellationToken.None);
            return Task.CompletedTask;
        }

        /// <summary>
        /// Writes the queued lines, for at most DrainTimeout. The host's token is ignored: with a chat stream open,
        /// Kestrel has already used up the time it covers.
        /// </summary>
        public async Task StopAsync(CancellationToken cancellationToken)
        {
            _queue.Writer.TryComplete();
            _stopping.Cancel();
            try
            {
                await _worker.WaitAsync(DrainTimeout, CancellationToken.None);
            }
            catch (TimeoutException)
            {
                Log.Warning("chat_log_drain_timed_out {Count}", _queue.Reader.Count + _writing);
            }
        }

        private async Task RunAsync()
        {
            var batch = new List<ChatLogEntry>(BatchSize);
            while (await _queue.Reader.WaitToReadAsync())
            {
                // Stopping ends the wait early.
                await Task.Delay(BatchInterval, _stopping.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                while (batch.Count < BatchSize && _queue.Reader.TryRead(out ChatLogEntry entry))
                {
                    batch.Add(entry);
                }

                _writing = batch.Count;
                await WriteBatch(batch);
                _writing = 0;
                batch.Clear();
            }
        }

        /// <summary>
        /// Never throws: a batch that still fails after the retries is logged and dropped, so it can't block the queue.
        /// A connection lost after the insert committed looks like a failure, so a retry can store its lines twice.
        /// </summary>
        private async Task WriteBatch(List<ChatLogEntry> batch)
        {
            for (int retry = 0; ; retry++)
            {
                try
                {
                    await _repository.AddBatch(batch);
                    return;
                }
                catch (Exception ex) when (retry < RetryDelays.Length && IsTransient(ex))
                {
                    Log.Warning(ex, "chat_log_write_retry {Count}", batch.Count);
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "chat_log_write_failed {Count}", batch.Count);
                    return;
                }

                await Task.Delay(RetryDelays[retry]);
            }
        }

        // Npgsql lets a failed host lookup through as a bare SocketException, and Docker's DNS doesn't know the database
        // container's name while it is stopped.
        private static bool IsTransient(Exception ex) => ex is DbException { IsTransient: true } or SocketException;
    }
}
