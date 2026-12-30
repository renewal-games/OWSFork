using System;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Npgsql;
using OWSData.Models.Composites;
using OWSData.Repositories.Implementations.Postgres;
using OWSShared.Options;
using Xunit;

namespace OWSTests.Database
{
    /// <summary>A zone's events are stored as one batch: an event the database refuses must not take the others with it.</summary>
    public class ZoneEventsTests : IClassFixture<PostgresTestDatabases>
    {
        private const int ZoneInstanceId = 7;

        private readonly PostgresTestDatabases _databases;
        public ZoneEventsTests(PostgresTestDatabases databases) => _databases = databases;

        // Both are valid JSON that JSONB refuses.
        [PostgresTheory]
        [InlineData(@"\u0000")]
        [InlineData(@"\ud83d")]
        public async Task OneRefusedEventKeepsTheRestOfTheBatch(string refusedText)
        {
            ZoneOpsRepository repository = Repository(_databases.ConnectionString(SchemaSource.Migrated));
            Guid customer = Guid.NewGuid();
            GameEventIn[] batch = { Event("Alice", "first"), Event("Bob", "a" + refusedText + "b"), Event("Carol", "last") };

            Assert.Equal(2, await repository.AddEvents(customer, ZoneInstanceId, batch));

            // GetEvents returns newest first.
            GameEventRow[] rows = (await repository.GetEvents(customer, "", "", 0, 10)).ToArray();
            Assert.Equal(new[] { "Carol", "Alice" }, rows.Select(row => row.CharacterName));
            Assert.Equal(new[] { "last", "first" }, rows.Select(row => Reason(row.Fields)));
            Assert.All(rows, row => Assert.Equal(ZoneInstanceId, row.MapInstanceID));

            // A zone that missed the reply sends the same events again.
            Assert.Equal(0, await repository.AddEvents(customer, ZoneInstanceId, batch));
            Assert.Equal(2, (await repository.GetEvents(customer, "", "", 0, 10)).Count());
        }

        // Only bad data is skipped. Swallowing an outage would tell the zone to forget events that were never stored.
        [PostgresFact]
        public async Task AnUnreachableDatabaseStillFails()
        {
            string missing = new NpgsqlConnectionStringBuilder(_databases.ConnectionString(SchemaSource.Migrated))
            {
                Database = "ows_test_missing_" + Guid.NewGuid().ToString("N")
            }.ConnectionString;

            await Assert.ThrowsAsync<PostgresException>(() =>
                Repository(missing).AddEvents(Guid.NewGuid(), ZoneInstanceId, new[] { Event("Alice", "first") }));
        }

        private static ZoneOpsRepository Repository(string connectionString) =>
            new(Microsoft.Extensions.Options.Options.Create(new StorageOptions { OWSDBConnectionString = connectionString }));

        private static GameEventIn Event(string character, string reasonJson)
        {
            using JsonDocument document = JsonDocument.Parse(
                $@"{{""id"":""{Guid.NewGuid()}"",""event"":""persistence_failed"",""ts"":""2026-10-22T10:00:00Z"",""character"":""{character}"",""reason"":""{reasonJson}""}}");
            GameEventIn parsed = GameEventIn.FromJson(document.RootElement);
            Assert.NotNull(parsed);
            return parsed;
        }

        private static string Reason(string fields)
        {
            using JsonDocument document = JsonDocument.Parse(fields);
            return document.RootElement.GetProperty("reason").GetString();
        }
    }
}
