using System;
using System.Threading.Tasks;
using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using OWSData.Models.Composites;
using OWSData.Models.StoredProcs;
using OWSData.Repositories.Implementations.Postgres;
using OWSShared.Options;
using Xunit;

namespace OWSTests.Database
{
    /// <summary>
    /// UsersRepository.CreateCharacterUsingDefaultCharacterValues copies a DefaultCharacterValues row into Characters.
    /// A set name that matches no row must fail instead of reporting a character that was never created.
    /// </summary>
    public class DefaultCharacterValuesTests : IClassFixture<PostgresTestDatabases>
    {
        private const SchemaSource Source = SchemaSource.SetupSql;

        private readonly PostgresTestDatabases _databases;

        public DefaultCharacterValuesTests(PostgresTestDatabases databases)
        {
            _databases = databases;
        }

        [PostgresTheory]
        [InlineData("Starter")]
        public async Task KnownSet_CreatesCharacterWithOneDefaultBag(string setName)
        {
            (UsersRepository users, Guid customerGUID, Guid userGUID) = await Seed(_databases.ConnectionString(Source));

            SuccessAndErrorMessage result = await users.CreateCharacterUsingDefaultCharacterValues(customerGUID, userGUID, "KnownSetChar", setName);

            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal(1, await CharacterCount(customerGUID, "KnownSetChar"));
            Assert.Equal(1, await CustomDataCount(customerGUID, "KnownSetChar"));

            await using var connection = new NpgsqlConnection(_databases.ConnectionString(Source));
            var bag = await connection.QuerySingleAsync<(string Name, int Size, int Width, int Height)>(
                @"SELECT I.InventoryName, I.InventorySize, I.InventoryWidth, I.InventoryHeight
                  FROM CharInventory I
                  JOIN Characters C ON C.CustomerGUID = I.CustomerGUID AND C.CharacterID = I.CharacterID
                  WHERE C.CustomerGUID = @CustomerGUID AND C.CharName = 'KnownSetChar'",
                new { CustomerGUID = customerGUID });
            Assert.Equal(("Bag", 16, 4, 4), bag);
        }

        [PostgresFact]
        public async Task KnownSet_AllowsBagSaveAndRejectsDuplicateWithoutAddingAnotherBag()
        {
            // The save and unique name index need migrations. Restore the setup.sql columns used by
            // default character creation in a private copy of the migrated database.
            string connectionString = await _databases.CreateDatabaseAsync(SchemaSource.Migrated);
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.ExecuteAsync(
                @"ALTER TABLE Characters
                      ADD COLUMN IF NOT EXISTS Email VARCHAR(256),
                      ADD COLUMN IF NOT EXISTS Perception FLOAT,
                      ADD COLUMN IF NOT EXISTS Acrobatics FLOAT,
                      ADD COLUMN IF NOT EXISTS Climb FLOAT,
                      ADD COLUMN IF NOT EXISTS Stealth FLOAT;
                  ALTER TABLE CharInventory
                      ADD COLUMN IF NOT EXISTS InventoryWidth INT,
                      ADD COLUMN IF NOT EXISTS InventoryHeight INT;");
            (UsersRepository users, Guid customerGUID, Guid userGUID) = await Seed(connectionString);
            var created = await users.CreateCharacterUsingDefaultCharacterValues(customerGUID, userGUID, "KnownSetChar", "Starter");
            Assert.True(created.Success, created.ErrorMessage);

            CharactersRepository characters = new(Microsoft.Extensions.Options.Options.Create(
                new StorageOptions { OWSDBBackend = "postgres", OWSDBConnectionString = connectionString }),
                NullLogger<CharactersRepository>.Instance);
            var saved = await characters.UpdateCharacterInventory(customerGUID, "KnownSetChar",
                new[] { new UpdateCharacterInventory { ItemIDTag = "Potion", Quantity = 1, InSlotNumber = 0 } }, ownerToken: null);
            Assert.True(saved.Success, saved.ReasonCode);

            var duplicate = await users.CreateCharacterUsingDefaultCharacterValues(customerGUID, userGUID, "KnownSetChar", "Starter");
            Assert.False(duplicate.Success);
            Assert.Equal(CharacterCreationMessages.CharacterNameAlreadyExists, duplicate.ErrorMessage);
            Assert.Equal(1, await connection.QuerySingleAsync<int>(
                "SELECT COUNT(*) FROM Characters WHERE CustomerGUID = @CustomerGUID", new { CustomerGUID = customerGUID }));
            Assert.Equal(1, await InventoryCount(connection, customerGUID));
            Assert.Equal("Potion", await connection.QuerySingleAsync<string>(
                @"SELECT I.ItemIDTag FROM CharInventoryItems I
                  JOIN CharInventory B ON B.CustomerGUID = I.CustomerGUID AND B.CharInventoryID = I.CharInventoryID
                  WHERE B.CustomerGUID = @CustomerGUID", new { CustomerGUID = customerGUID }));
        }

        [PostgresTheory]
        [InlineData("doesnotexist")]
        [InlineData(null)]
        public async Task UnknownSet_FailsAndCreatesNothing(string setName)
        {
            (UsersRepository users, Guid customerGUID, Guid userGUID) = await Seed(_databases.ConnectionString(Source));

            SuccessAndErrorMessage result = await users.CreateCharacterUsingDefaultCharacterValues(customerGUID, userGUID, "UnknownSetChar", setName);

            Assert.False(result.Success);
            Assert.Equal(CharacterCreationMessages.UnknownDefaultCharacterSet, result.ErrorMessage);
            Assert.Equal(0, await CharacterCount(customerGUID, "UnknownSetChar"));
            await using var connection = new NpgsqlConnection(_databases.ConnectionString(Source));
            Assert.Equal(0, await InventoryCount(connection, customerGUID));
        }

        private static Task<int> InventoryCount(NpgsqlConnection connection, Guid customerGUID) =>
            connection.QuerySingleAsync<int>("SELECT COUNT(*) FROM CharInventory WHERE CustomerGUID = @CustomerGUID",
                new { CustomerGUID = customerGUID });

        private static async Task<(UsersRepository, Guid, Guid)> Seed(string connectionString)
        {
            UsersRepository users = new(Microsoft.Extensions.Options.Options.Create(
                new StorageOptions { OWSDBBackend = "postgres", OWSDBConnectionString = connectionString }),
                NullLogger<UsersRepository>.Instance);
            Guid customerGUID = Guid.NewGuid();

            Assert.True((await users.RegisterUser(customerGUID, "defaults@example.com", "pw", "Default", "User")).Success);

            await using var connection = new NpgsqlConnection(connectionString);
            Guid userGUID = await connection.QuerySingleAsync<Guid>(
                "SELECT UserGUID FROM Users WHERE CustomerGUID = @CustomerGUID AND Email = 'defaults@example.com'",
                new { CustomerGUID = customerGUID });
            await connection.ExecuteAsync(
                @"WITH DCV AS (
                      INSERT INTO DefaultCharacterValues (CustomerGUID, DefaultSetName, StartingMapName, X, Y, Z)
                      VALUES (@CustomerGUID, 'Starter', 'StartMap', 1, 2, 3)
                      RETURNING DefaultCharacterValuesID)
                  INSERT INTO DefaultCustomCharacterData (CustomerGUID, DefaultCharacterValuesID, CustomFieldName, FieldValue)
                  SELECT @CustomerGUID, DefaultCharacterValuesID, 'Hair', 'Short' FROM DCV",
                new { CustomerGUID = customerGUID });

            return (users, customerGUID, userGUID);
        }

        private async Task<int> CharacterCount(Guid customerGUID, string characterName)
        {
            await using var connection = new NpgsqlConnection(_databases.ConnectionString(Source));
            return await connection.QuerySingleAsync<int>(
                "SELECT COUNT(*)::INT FROM Characters WHERE CustomerGUID = @CustomerGUID AND CharName = @CharName",
                new { CustomerGUID = customerGUID, CharName = characterName });
        }

        private async Task<int> CustomDataCount(Guid customerGUID, string characterName)
        {
            await using var connection = new NpgsqlConnection(_databases.ConnectionString(Source));
            return await connection.QuerySingleAsync<int>(
                @"SELECT COUNT(*)::INT FROM CustomCharacterData CCD
                  INNER JOIN Characters C ON C.CustomerGUID = CCD.CustomerGUID AND C.CharacterID = CCD.CharacterID
                  WHERE C.CustomerGUID = @CustomerGUID AND C.CharName = @CharName",
                new { CustomerGUID = customerGUID, CharName = characterName });
        }
    }
}
