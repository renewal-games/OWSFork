using System;
using System.Threading.Tasks;
using Dapper;
using Npgsql;
using OWSData.Models.Composites;
using OWSData.Repositories.Implementations.Postgres;
using OWSShared.Options;
using Xunit;

namespace OWSTests.Database
{
    public class CharacterSaveDataTests : IClassFixture<PostgresTestDatabases>
    {
        private readonly PostgresTestDatabases _databases;

        public CharacterSaveDataTests(PostgresTestDatabases databases)
        {
            _databases = databases;
        }

        [PostgresTheory]
        [InlineData(SchemaSource.Migrated, true)]
        [InlineData(SchemaSource.Migrated, false)]
        public async Task GetSaveDataByCharName_SucceedsForCharacterWithoutInventory(SchemaSource source, bool hasGuid)
        {
            Guid customerGUID = Guid.NewGuid();
            Guid? charGuid = hasGuid ? Guid.NewGuid() : null;
            await SeedCharacter(source, customerGUID, charGuid, "GoldOnly", gold: 250);
            var repository = CreateRepository(source);

            CharacterSaveData data = await repository.GetSaveDataByCharName(customerGUID, "GoldOnly");

            Assert.True(data.Success);
            Assert.Equal(charGuid?.ToString(), data.CharGuid);
            Assert.Equal(250, Assert.Single(data.CharCurrency).Gold);
            Assert.Empty(data.CharInventory);
        }

        [PostgresTheory]
        [InlineData(SchemaSource.Migrated)]
        public async Task LookupsByCharName_OnlyReturnCustomerStatsAndQuestsWhenCharacterIDsOverlap(SchemaSource source)
        {
            const int sharedID = 42;
            Guid customer = Guid.NewGuid();
            Guid otherCustomer = Guid.NewGuid();
            await SeedCharacter(source, customer, Guid.NewGuid(), "Hero", gold: 0, characterID: sharedID);
            await SeedCharacter(source, otherCustomer, Guid.NewGuid(), "OtherHero", gold: 0, characterID: sharedID);
            await using var connection = new NpgsqlConnection(_databases.ConnectionString(source));
            await connection.ExecuteAsync(
                @"INSERT INTO CharStats (CustomerGUID, CharacterID, StatIdentifier, Value)
                  VALUES (@Customer, @SharedID, 'BaseLevel', 5), (@OtherCustomer, @SharedID, 'BaseLevel', 10);
                  INSERT INTO CharQuests (CustomerGUID, CharacterID, QuestIDTag, QuestJournalTagContainer)
                  VALUES (@Customer, @SharedID, 'Quest1', ''), (@OtherCustomer, @SharedID, 'Quest2', '')",
                new { Customer = customer, OtherCustomer = otherCustomer, SharedID = sharedID });

            var repository = CreateRepository(source);
            var stats = await repository.GetCharStatsByCharName(customer, "Hero");
            var quests = await repository.GetCharQuetsByCharName(customer, "Hero");
            CharacterSaveData data = await repository.GetSaveDataByCharName(customer, "Hero");

            Assert.Multiple(
                () => Assert.Equal(5, Assert.Single(stats).Value),
                () => Assert.Equal("Quest1", Assert.Single(quests).QuestIDTag),
                () => Assert.Equal(5, Assert.Single(data.CharStats).Value),
                () => Assert.Equal("Quest1", Assert.Single(data.CharQuests).QuestIDTag));
        }

        [PostgresTheory]
        [InlineData(SchemaSource.Migrated)]
        public async Task GetSaveDataByCharName_ReturnsErrorForUnknownCharacter(SchemaSource source)
        {
            var repository = CreateRepository(source);

            CharacterSaveData data = await repository.GetSaveDataByCharName(Guid.NewGuid(), "Unknown");

            Assert.False(data.Success);
            Assert.False(string.IsNullOrWhiteSpace(data.ErrorMessage));
            Assert.Empty(data.CharStats);
            Assert.Empty(data.CharQuests);
            Assert.Empty(data.CharInventory);
            Assert.Empty(data.CharCurrency);
        }

        private CharactersRepository CreateRepository(SchemaSource source)
        {
            return new CharactersRepository(Microsoft.Extensions.Options.Options.Create(new StorageOptions
            {
                OWSDBBackend = "postgres",
                OWSDBConnectionString = _databases.ConnectionString(source)
            }), Microsoft.Extensions.Logging.Abstractions.NullLogger<CharactersRepository>.Instance);
        }

        private async Task SeedCharacter(SchemaSource source, Guid customerGUID, Guid? charGuid, string charName, int gold, int? characterID = null)
        {
            await using var connection = new NpgsqlConnection(_databases.ConnectionString(source));
            int classID = await connection.QuerySingleAsync<int>(
                @"INSERT INTO Class (CustomerGUID, ClassName, StartingMapName, X, Y, Z)
                  VALUES (@CustomerGUID, 'TestClass', 'TestMap', 0, 0, 0)
                  RETURNING ClassID",
                new { CustomerGUID = customerGUID });
            await connection.ExecuteAsync(
                @"INSERT INTO Characters (CustomerGUID, CharacterID, CharGuid, CharName, X, Y, Z, ClassID, Gold)
                  VALUES (@CustomerGUID, COALESCE(@CharacterID, nextval('characters_characterid_seq')),
                          @CharGuid, @CharName, 0, 0, 0, @ClassID, @Gold)",
                new { CustomerGUID = customerGUID, CharacterID = characterID, CharGuid = charGuid, CharName = charName, ClassID = classID, Gold = gold });
        }
    }
}
