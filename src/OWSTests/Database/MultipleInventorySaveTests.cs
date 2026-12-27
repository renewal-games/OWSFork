using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Dapper;
using Npgsql;
using OWSData.Models.Composites;
using OWSData.Models.StoredProcs;
using OWSData.Repositories.Implementations.Postgres;
using OWSShared.Options;
using Xunit;

namespace OWSTests.Database
{
    /// <summary>
    /// The bag is loaded from the items of every CharInventory row a character has, but each whole-bag save replaces
    /// the items of one row. A character with a second row (storage built as another CharInventory, or a manual
    /// insert) would have both rows' items written into one and the other row's originals kept, so every relog would load
    /// them twice. The saves refuse such a character instead. Character creation inserts one 'Bag' row, so this is not
    /// reachable today. Migrated schema only: EconomyRevision and InventorySaveSeq are not in setup.sql.
    /// </summary>
    public class MultipleInventorySaveTests : IClassFixture<PostgresTestDatabases>
    {
        private const string CharName = "TwoBags";

        private readonly PostgresTestDatabases _databases;

        public MultipleInventorySaveTests(PostgresTestDatabases databases)
        {
            _databases = databases;
        }

        [PostgresTheory]
        [InlineData(SchemaSource.Migrated)]
        public async Task Load_ReadsTheItemsOfEveryInventory(SchemaSource source)
        {
            Guid customerGUID = await SeedCharacterWithTwoInventories(source);

            IEnumerable<GetCharInventoryByCharName> loaded = await Characters(source).GetCharInventoryByCharName(customerGUID, CharName);

            Assert.Equal(new[] { "Sword", "StoredPotion" }, loaded.OrderBy(i => i.InSlotNumber).Select(i => i.ItemIDTag).ToArray());
        }

        [PostgresTheory]
        [InlineData(SchemaSource.Migrated)]
        public async Task UpdateCharacterInventory_WithTwoInventories_IsRefusedAndNothingDuplicates(SchemaSource source)
        {
            Guid customerGUID = await SeedCharacterWithTwoInventories(source);
            List<UpdateCharacterInventory> bag = await LoadedBag(source, customerGUID);

            UpdateCharacterInventoryResponse result = await Characters(source).UpdateCharacterInventory(customerGUID, CharName,
                bag, ownerToken: null);

            await AssertInventoriesUnchanged(source, customerGUID);
            Assert.False(result.Success);
            Assert.Equal("multiple_inventories", result.ReasonCode);
        }

        [PostgresTheory]
        [InlineData(SchemaSource.Migrated)]
        public async Task UpdateCharacterData_WithTwoInventories_IsRefusedAndNothingDuplicates(SchemaSource source)
        {
            Guid customerGUID = await SeedCharacterWithTwoInventories(source);
            List<UpdateCharacterInventory> bag = await LoadedBag(source, customerGUID);

            UpdateCharacterDataResponse result = await Characters(source).UpdateCharacterData(customerGUID, CharName,
                new List<UpdateCharacterQuest>(), bag, new List<UpdateCharacterStats>(), ownerToken: null);

            await AssertInventoriesUnchanged(source, customerGUID);
            Assert.False(result.Success);
            Assert.Equal("multiple_inventories", result.ReasonCode);
        }

        [PostgresTheory]
        [InlineData(SchemaSource.Migrated)]
        public async Task CommitRewardClaim_WithTwoInventories_IsRefusedAndNothingDuplicates(SchemaSource source)
        {
            Guid customerGUID = await SeedCharacterWithTwoInventories(source);
            List<UpdateCharacterInventory> bag = await LoadedBag(source, customerGUID);
            bag.Add(new UpdateCharacterInventory { ItemIDTag = "RewardBow", Quantity = 1, InSlotNumber = 1, CustomData = "" });

            UpdateCharacterDataResponse result = await Characters(source).CommitRewardClaim(customerGUID, CharName, Guid.NewGuid(),
                bag, new List<UpdateCharacterQuest>(), "CharacterPersistentData", "{}", ownerToken: null,
                expectedRevision: await Revision(source, customerGUID), saveSeq: null);

            await AssertInventoriesUnchanged(source, customerGUID);
            Assert.False(result.Success);
            Assert.Equal("multiple_inventories", result.ReasonCode);
        }

        [PostgresTheory]
        [InlineData(SchemaSource.Migrated)]
        public async Task VendorTrade_WithTwoInventories_IsRefusedAndNothingDuplicates(SchemaSource source)
        {
            Guid customerGUID = await SeedCharacterWithTwoInventories(source);
            List<UpdateCharacterInventory> bag = await LoadedBag(source, customerGUID);
            var input = new VendorTradeInput
            {
                OperationId = Guid.NewGuid(),
                CharacterID = await CharacterID(source, customerGUID),
                ExpectedRevision = await Revision(source, customerGUID),
                PostTradeInventory = bag
            };

            Exception refusal = await Record.ExceptionAsync(() => Shops(source).VendorTrade(customerGUID, input, ownerToken: null));

            await AssertInventoriesUnchanged(source, customerGUID);
            Assert.IsType<InvalidOperationException>(refusal);
        }

        // The bag as a zone server holds it after loading the character: both inventories' items.
        private async Task<List<UpdateCharacterInventory>> LoadedBag(SchemaSource source, Guid customerGUID) =>
            (await Characters(source).GetCharInventoryByCharName(customerGUID, CharName))
                .Select(i => new UpdateCharacterInventory
                {
                    ItemIDTag = i.ItemIDTag,
                    Quantity = i.Quantity,
                    InSlotNumber = i.InSlotNumber,
                    CustomData = i.CustomData,
                    InstanceId = i.InstanceId
                })
                .ToList();

        private async Task AssertInventoriesUnchanged(SchemaSource source, Guid customerGUID)
        {
            await using var connection = new NpgsqlConnection(_databases.ConnectionString(source));
            string[] rows = (await connection.QueryAsync<string>(
                @"SELECT CI.InventoryName || ':' || CII.ItemIDTag || '@' || CII.InSlotNumber
                  FROM CharInventoryItems CII
                  JOIN CharInventory CI ON CI.CustomerGUID = CII.CustomerGUID AND CI.CharInventoryID = CII.CharInventoryID
                  WHERE CII.CustomerGUID = @CustomerGUID
                  ORDER BY CI.InventoryName, CII.InSlotNumber",
                new { CustomerGUID = customerGUID })).ToArray();
            Assert.Equal(new[] { "Bag:Sword@0", "Storage:StoredPotion@5" }, rows);
        }

        private StorageOptions Storage(SchemaSource source) =>
            new() { OWSDBBackend = "postgres", OWSDBConnectionString = _databases.ConnectionString(source) };

        private CharactersRepository Characters(SchemaSource source) => new(Microsoft.Extensions.Options.Options.Create(Storage(source)), Microsoft.Extensions.Logging.Abstractions.NullLogger<CharactersRepository>.Instance);

        private PlayerShopsRepository Shops(SchemaSource source) => new(Microsoft.Extensions.Options.Options.Create(Storage(source)));

        // A character with the 'Bag' row creation makes (Sword in slot 0) and a second CharInventory row (StoredPotion in slot 5).
        private async Task<Guid> SeedCharacterWithTwoInventories(SchemaSource source)
        {
            Guid customerGUID = Guid.NewGuid();
            await using var connection = new NpgsqlConnection(_databases.ConnectionString(source));
            int characterID = await connection.QuerySingleAsync<int>(
                @"INSERT INTO Characters (CustomerGUID, CharName, X, Y, Z, ClassID)
                  VALUES (@CustomerGUID, @CharName, 0, 0, 0, 0)
                  RETURNING CharacterID",
                new { CustomerGUID = customerGUID, CharName });
            await AddInventoryWithItem(connection, customerGUID, characterID, "Bag", "Sword", 0);
            await AddInventoryWithItem(connection, customerGUID, characterID, "Storage", "StoredPotion", 5);
            return customerGUID;
        }

        private static async Task AddInventoryWithItem(NpgsqlConnection connection, Guid customerGUID, int characterID,
            string inventoryName, string item, int slot)
        {
            int inventoryID = await connection.QuerySingleAsync<int>(
                @"INSERT INTO CharInventory (CustomerGUID, CharacterID, InventoryName, InventorySize)
                  VALUES (@CustomerGUID, @CharacterID, @InventoryName, 16)
                  RETURNING CharInventoryID",
                new { CustomerGUID = customerGUID, CharacterID = characterID, InventoryName = inventoryName });
            await connection.ExecuteAsync(
                @"INSERT INTO CharInventoryItems (CustomerGUID, CharInventoryID, ItemIDTag, Quantity, InSlotNumber, CustomData)
                  VALUES (@CustomerGUID, @CharInventoryID, @Item, 1, @Slot, '')",
                new { CustomerGUID = customerGUID, CharInventoryID = inventoryID, Item = item, Slot = slot });
        }

        private async Task<int> CharacterID(SchemaSource source, Guid customerGUID)
        {
            await using var connection = new NpgsqlConnection(_databases.ConnectionString(source));
            return await connection.QuerySingleAsync<int>(
                "SELECT CharacterID FROM Characters WHERE CustomerGUID = @CustomerGUID AND CharName = @CharName",
                new { CustomerGUID = customerGUID, CharName });
        }

        private async Task<long> Revision(SchemaSource source, Guid customerGUID)
        {
            await using var connection = new NpgsqlConnection(_databases.ConnectionString(source));
            return await connection.QuerySingleAsync<long>(
                "SELECT EconomyRevision FROM Characters WHERE CustomerGUID = @CustomerGUID AND CharName = @CharName",
                new { CustomerGUID = customerGUID, CharName });
        }
    }
}
