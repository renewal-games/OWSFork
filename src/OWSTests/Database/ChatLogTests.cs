using System;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using OWSChat.Service;
using OWSData.Models.Composites;
using OWSData.Repositories.Implementations.Postgres;
using OWSShared.Options;
using Xunit;

namespace OWSTests.Database
{
    public class ChatLogTests : IClassFixture<PostgresTestDatabases>
    {
        private readonly PostgresTestDatabases _databases;
        public ChatLogTests(PostgresTestDatabases databases) => _databases = databases;

        [PostgresTheory]
        [InlineData("Bob", "Eve", "he\0ll\0o")]
        [InlineData("Bob", "E\0ve", "hello")]
        [InlineData("B\0ob", "Eve", "hello")]
        public async Task NulInOneWhisperPreservesTheWholeBatch(string sender, string target, string message)
        {
            var options = new StorageOptions { OWSDBConnectionString = _databases.ConnectionString(SchemaSource.Migrated) };
            var repository = new ChatLogRepository(Microsoft.Extensions.Options.Options.Create(options));
            var writer = new ChatLogWriter(repository);
            Guid customer = Guid.NewGuid();

            // With 50 visible characters the last letter is lost if truncation precedes NUL removal.
            string prefix = new string('x', 47);
            Enqueue("Alice", null, "first");
            Enqueue(prefix + sender, prefix + target, message);
            Enqueue("Carol", null, "last");

            // The writer flushes asynchronously. Search returns newest first.
            var timer = Stopwatch.StartNew();
            ChatLogEntry[] rows;
            do
            {
                await Task.Delay(200);
                rows = (await repository.Search(customer, "", "", 0, 3)).ToArray();
            } while (rows.Length < 3 && timer.Elapsed < TimeSpan.FromSeconds(10));

            Assert.Equal(new[] { "Carol", prefix + "Bob", "Alice" }, rows.Select(row => row.SenderName));
            Assert.Equal(new[] { "last", "hello", "first" }, rows.Select(row => row.Message));
            Assert.Equal(new[] { null, prefix + "Eve", null }, rows.Select(row => row.TargetName));

            void Enqueue(string name, string recipient, string text) => writer.Enqueue(new ChatLogEntry
            {
                CustomerGUID = customer,
                CreateDate = DateTime.UtcNow,
                Channel = recipient == null ? "general" : "whisper",
                SenderName = name,
                TargetName = recipient,
                Message = text
            });
        }
    }
}
