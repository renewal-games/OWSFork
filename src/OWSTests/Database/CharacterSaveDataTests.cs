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
        [InlineData(SchemaSource.Migrated)]
        public async Task GetSaveDataByCharName_ReturnsGuidAndGoldForCharacterWithoutInventory(SchemaSource source)
        {
            Guid customerGUID = Guid.NewGuid();
            Guid charGuid = Guid.NewGuid();
            await SeedCharacter(source, customerGUID, charGuid, "GoldOnly", gold: 250);
            var repository = new CharactersRepository(Microsoft.Extensions.Options.Options.Create(new StorageOptions
            {
                OWSDBBackend = "postgres",
                OWSDBConnectionString = _databases.ConnectionString(source)
            }));

            CharacterSaveData data = await repository.GetSaveDataByCharName(customerGUID, "GoldOnly");

            Assert.Equal(charGuid.ToString(), data.CharGuid);
            Assert.Equal(250, Assert.Single(data.CharCurrency).Gold);
            Assert.Empty(data.CharInventory);
        }

        private async Task SeedCharacter(SchemaSource source, Guid customerGUID, Guid charGuid, string charName, int gold)
        {
            await using var connection = new NpgsqlConnection(_databases.ConnectionString(source));
            int classID = await connection.QuerySingleAsync<int>(
                @"INSERT INTO Class (CustomerGUID, ClassName, StartingMapName, X, Y, Z)
                  VALUES (@CustomerGUID, 'TestClass', 'TestMap', 0, 0, 0)
                  RETURNING ClassID",
                new { CustomerGUID = customerGUID });
            await connection.ExecuteAsync(
                @"INSERT INTO Characters (CustomerGUID, CharGuid, CharName, X, Y, Z, ClassID, Gold)
                  VALUES (@CustomerGUID, @CharGuid, @CharName, 0, 0, 0, @ClassID, @Gold)",
                new { CustomerGUID = customerGUID, CharGuid = charGuid, CharName = charName, ClassID = classID, Gold = gold });
        }
    }
}
