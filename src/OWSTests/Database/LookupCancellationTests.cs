using System;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using Npgsql;
using OWSData.Repositories.Implementations.Postgres;
using OWSShared.Options;
using Xunit;

namespace OWSTests.Database
{
    /// <summary>
    /// The session and sanctions lookups that chat repeats for every open stream pass their cancellation token to
    /// Npgsql, so a caller that gives up on one (a timeout, the session's deadline, the stream closing) also stops it
    /// in the database instead of leaving it queued or running there. Each lookup is blocked behind a lock held by
    /// another transaction, then cancelled; no backend may still be waiting on that lock afterwards.
    /// </summary>
    public class LookupCancellationTests : IClassFixture<PostgresTestDatabases>
    {
        private readonly PostgresTestDatabases _databases;

        public LookupCancellationTests(PostgresTestDatabases databases)
        {
            _databases = databases;
        }

        [PostgresTheory]
        [InlineData("UserSessions")]
        [InlineData("AccountSanctions")]
        public async Task CancelledLookup_StopsWaitingInTheDatabase(string table)
        {
            const SchemaSource source = SchemaSource.Migrated;
            string connectionString = _databases.ConnectionString(source);
            var storage = Microsoft.Extensions.Options.Options.Create(new StorageOptions { OWSDBBackend = "postgres", OWSDBConnectionString = connectionString });

            await using var blocker = new NpgsqlConnection(connectionString);
            await blocker.OpenAsync();
            await using var lockTx = await blocker.BeginTransactionAsync();
            await blocker.ExecuteAsync($"LOCK TABLE {table} IN ACCESS EXCLUSIVE MODE", transaction: lockTx);

            using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
            Task lookup = table == "UserSessions"
                ? new UsersRepository(storage, Microsoft.Extensions.Logging.Abstractions.NullLogger<UsersRepository>.Instance)
                    .GetUserSession(Guid.NewGuid(), Guid.NewGuid(), cancel.Token)
                : new SanctionsRepository(storage).GetActive(Guid.NewGuid(), Guid.NewGuid(), cancel.Token);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => lookup.WaitAsync(TimeSpan.FromSeconds(10)));

            // Still holding the lock: the cancelled query must not be left behind waiting for it.
            await using var observer = new NpgsqlConnection(connectionString);
            long waiting = 1;
            for (int i = 0; i < 100 && waiting > 0; i++)
            {
                waiting = await observer.QuerySingleAsync<long>(
                    "SELECT COUNT(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'");
                if (waiting > 0)
                    await Task.Delay(20);
            }
            Assert.Equal(0, waiting);
            await lockTx.RollbackAsync();
        }
    }
}
