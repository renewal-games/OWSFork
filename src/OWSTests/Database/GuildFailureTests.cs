using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Dapper;
using GuildServiceApp.Protos;
using Microsoft.Extensions.Logging;
using Npgsql;
using OWSData.Repositories.Implementations.Postgres;
using OWSShared.Options;
using Xunit;

namespace OWSTests.Database
{
    /// <summary>
    /// A guild write that fails must be logged and reach the caller, not come back as the unchanged request, and a failed
    /// guild load must put a fixed message in GuildError, which is sent to the client, never the exception text.
    /// The guild procedures are in no Postgres script, so on the migrated schema (which has the tables) each call fails by itself.
    /// </summary>
    public class GuildFailureTests : IClassFixture<PostgresTestDatabases>
    {
        private const string CharName = "Hero";

        private readonly PostgresTestDatabases _databases;
        private readonly CapturingLogger _logger = new();

        public GuildFailureTests(PostgresTestDatabases databases)
        {
            _databases = databases;
        }

        [PostgresTheory]
        [InlineData(GuildAction.MessageTypeCreate)]
        [InlineData(GuildAction.MessageTypeAdd)]
        public async Task CreateGuildOrAddMember_FailedWriteIsLoggedAndThrown(GuildAction action)
        {
            var request = new GuildToSend
            {
                GuildAction = action,
                GuildInfo = new GuildInfo { GuildName = "Test\r\nGuild", GuildGuid = Guid.NewGuid().ToString() },
                GuildMembers = { new GuildMemberInfo { CharName = CharName, CharGuid = Guid.NewGuid().ToString() } }
            };

            var thrown = await Assert.ThrowsAsync<PostgresException>(() => Repository().CreateGuildOrAddMember(Guid.NewGuid(), request));

            AssertLogged(thrown, "Test??Guild");
        }

        [PostgresFact]
        public async Task AddGuildAbilities_FailedWriteIsLoggedAndThrown()
        {
            string guildGuid = Guid.NewGuid().ToString();
            var request = new GuildToSend
            {
                GuildAction = GuildAction.MessageTypeAbility,
                GuildInfo = new GuildInfo { GuildGuid = guildGuid },
                GuildAbility = new GuildAbility { GuildAbilities = { 1 } }
            };

            var thrown = await Assert.ThrowsAsync<PostgresException>(() => Repository().AddGuildAbilities(Guid.NewGuid(), request));

            AssertLogged(thrown, guildGuid);
        }

        [PostgresFact]
        public async Task GetInitialGuildSettings_FailureIsLoggedAndReturnsFixedMessage()
        {
            Guid customerGUID = Guid.NewGuid();
            await SeedCharacter(customerGUID, inGuild: true);

            GuildToSend result = await Repository().GetInitialGuildSettings(customerGUID, CharName);

            Assert.Equal(CharactersRepository.LoadGuildFailedMessage, result.GuildError);
            (_, Exception logged, _) = Assert.Single(_logger.Entries);
            AssertLogged(Assert.IsType<PostgresException>(logged), CharName);
        }

        [PostgresFact]
        public async Task GetInitialGuildSettings_CharacterWithoutGuildIsNotAnError()
        {
            Guid customerGUID = Guid.NewGuid();
            await SeedCharacter(customerGUID, inGuild: false);

            GuildToSend result = await Repository().GetInitialGuildSettings(customerGUID, CharName);

            Assert.Equal(string.Empty, result.GuildError);
            Assert.Empty(result.GuildMembers);
            Assert.Empty(_logger.Entries);
        }

        private void AssertLogged(Exception expected, string expectedText)
        {
            (LogLevel level, Exception exception, string message) = Assert.Single(_logger.Entries);
            Assert.Equal(LogLevel.Error, level);
            Assert.Same(expected, exception);
            Assert.Contains(expectedText, message);
        }

        private CharactersRepository Repository() => new(
            Microsoft.Extensions.Options.Options.Create(new StorageOptions
            {
                OWSDBBackend = "postgres",
                OWSDBConnectionString = _databases.ConnectionString(SchemaSource.Migrated)
            }),
            _logger);

        private async Task SeedCharacter(Guid customerGUID, bool inGuild)
        {
            await using var connection = new NpgsqlConnection(_databases.ConnectionString(SchemaSource.Migrated));
            int characterID = await connection.QuerySingleAsync<int>(
                @"WITH U AS (
                      INSERT INTO Users (UserGUID, CustomerGUID, FirstName, LastName, Email, PasswordHash, CreateDate, LastAccess, Role)
                      VALUES (gen_random_uuid(), @CustomerGUID, 'Test', 'User', 'guild@example.com', 'x', NOW(), NOW(), 'Player')
                      RETURNING UserGUID)
                  INSERT INTO Characters (CustomerGUID, UserGUID, CharName, MapName, X, Y, Z, ClassID)
                  SELECT @CustomerGUID, U.UserGUID, @CharName, 'Map', 0, 0, 0, 1 FROM U
                  RETURNING CharacterID",
                new { CustomerGUID = customerGUID, CharName });

            if (inGuild)
            {
                await connection.ExecuteAsync(
                    @"INSERT INTO GuildMember (CustomerGUID, GuildID, CharacterID, GuildRank, GuildJoinedDate)
                      VALUES (@CustomerGUID, 1, @CharacterID, 0, NOW())",
                    new { CustomerGUID = customerGUID, CharacterID = characterID });
            }
        }

        private sealed class CapturingLogger : ILogger<CharactersRepository>
        {
            public List<(LogLevel Level, Exception Exception, string Message)> Entries { get; } = new();

            public IDisposable BeginScope<TState>(TState state) => null;
            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception,
                Func<TState, Exception, string> formatter) => Entries.Add((logLevel, exception, formatter(state, exception)));
        }
    }
}
