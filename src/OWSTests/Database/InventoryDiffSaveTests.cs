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
    /// A whole-bag save writes only the slots that changed. The zone server sends the bag on every autosave, changed or
    /// not, and each save used to delete and re-insert every item. Every test runs through each repository method that
    /// writes a bag; VendorTrade stands for the shop economy, whose methods share PlayerShopsRepository.ReplaceInventory.
    /// Migrated schema only: InstanceId and EconomyRevision are not in setup.sql.
    /// </summary>
    public class InventoryDiffSaveTests : IClassFixture<PostgresTestDatabases>
    {
        private const string CharName = "Saver";
        private const string OtherCharName = "Bystander";
        private const string SwordId = "0123456789ABCDEF0123456789ABCDEF";
        private const string OtherId = "FEDCBA9876543210FEDCBA9876543210";

        public enum BagWrite
        {
            UpdateCharacterInventory,
            UpdateCharacterData,
            CommitRewardClaim,
            VendorTrade
        }

        private readonly PostgresTestDatabases _databases;

        public InventoryDiffSaveTests(PostgresTestDatabases databases) => _databases = databases;

        private string ConnectionString => _databases.ConnectionString(SchemaSource.Migrated);

        public static TheoryData<BagWrite> BagWrites() => new(Enum.GetValues<BagWrite>());

        [PostgresTheory]
        [MemberData(nameof(BagWrites))]
        public async Task UnchangedBag_WritesNoItemRows(BagWrite write)
        {
            Guid customerGUID = await SeedCharacters();
            Dictionary<int, StoredRow> before = await Rows(customerGUID, CharName);

            // In another order than stored: only the slot number says where an item is.
            await Save(write, customerGUID, Enumerable.Reverse(StartingBag()).ToList());

            Assert.Equal(before, await Rows(customerGUID, CharName));
        }

        [PostgresTheory]
        [MemberData(nameof(BagWrites))]
        public async Task ChangedSlot_LeavesTheOtherRowsAlone(BagWrite write)
        {
            Guid customerGUID = await SeedCharacters();
            Dictionary<int, StoredRow> before = await Rows(customerGUID, CharName);
            List<UpdateCharacterInventory> bag = StartingBag();
            bag[1].Quantity = 4;

            await Save(write, customerGUID, bag);

            Dictionary<int, StoredRow> after = await Rows(customerGUID, CharName);
            await AssertStored(customerGUID, bag);
            Assert.NotEqual(before[1], after[1]);
            Assert.Equal(before[0], after[0]);
            Assert.Equal(before[2], after[2]);
        }

        [PostgresTheory]
        [MemberData(nameof(BagWrites))]
        public async Task ItemMovedToAnEmptySlot_LeavesItsOldSlotEmpty(BagWrite write)
        {
            Guid customerGUID = await SeedCharacters();
            List<UpdateCharacterInventory> bag = StartingBag();
            bag[0].InSlotNumber = 9;

            await Save(write, customerGUID, bag);

            await AssertStored(customerGUID, bag);
        }

        [PostgresTheory]
        [MemberData(nameof(BagWrites))]
        public async Task SwappedSlots_AreStored(BagWrite write)
        {
            Guid customerGUID = await SeedCharacters();
            List<UpdateCharacterInventory> bag = StartingBag();
            (bag[0].InSlotNumber, bag[1].InSlotNumber) = (bag[1].InSlotNumber, bag[0].InSlotNumber);

            await Save(write, customerGUID, bag);

            await AssertStored(customerGUID, bag);
        }

        // Each compared column on its own: one left out of the comparison would keep the stored value.
        [PostgresTheory]
        [MemberData(nameof(BagWrites))]
        public async Task EveryColumnChange_IsStored(BagWrite write)
        {
            Guid customerGUID = await SeedCharacters();
            List<UpdateCharacterInventory> bag = StartingBag();
            var changes = new Action<UpdateCharacterInventory>[]
            {
                item => item.ItemIDTag = "Axe",
                item => item.Quantity = 2,
                item => item.CustomData = "{\"refine\":2}",
                item => item.CustomData = null,
                item => item.CustomData = "",
                item => item.CustomData = "{\"refine\":3}",
                item => item.InstanceId = OtherId,
                item => item.InstanceId = null,
                item => item.InstanceId = SwordId
            };

            foreach (Action<UpdateCharacterInventory> change in changes)
            {
                change(bag[0]);
                await Save(write, customerGUID, bag);
                await AssertStored(customerGUID, bag);
            }
        }

        [PostgresTheory]
        [MemberData(nameof(BagWrites))]
        public async Task EmptiedBag_AndTheNextFullOne_AreStored(BagWrite write)
        {
            Guid customerGUID = await SeedCharacters();
            Dictionary<int, StoredRow> bystander = await Rows(customerGUID, OtherCharName);

            await Save(write, customerGUID, new List<UpdateCharacterInventory>());
            Assert.Empty(await Rows(customerGUID, CharName));

            await Save(write, customerGUID, StartingBag());
            await AssertStored(customerGUID, StartingBag());

            // Another character's bag, with the same slots, is not touched.
            Assert.Equal(bystander, await Rows(customerGUID, OtherCharName));
        }

        /// <summary>The ways a bag can name a slot twice. The first three must not pass as "nothing changed".</summary>
        public enum Duplicate
        {
            StoredSlotTwiceUnchanged,
            StoredSlotUnchangedThenChanged,
            StoredSlotChangedThenUnchanged,
            StoredSlotTwiceChanged,
            NewSlotTwice
        }

        public static TheoryData<BagWrite, Duplicate> DuplicateSlots()
        {
            var data = new TheoryData<BagWrite, Duplicate>();
            foreach (BagWrite write in Enum.GetValues<BagWrite>())
            {
                foreach (Duplicate duplicate in Enum.GetValues<Duplicate>())
                {
                    data.Add(write, duplicate);
                }
            }
            return data;
        }

        [PostgresTheory]
        [MemberData(nameof(DuplicateSlots))]
        public async Task DuplicateSlot_IsRefusedAndTheStoredBagKept(BagWrite write, Duplicate duplicate)
        {
            Guid customerGUID = await SeedCharacters();
            Dictionary<int, StoredRow> before = await Rows(customerGUID, CharName);
            UpdateCharacterInventory unchanged = StartingBag()[0];
            UpdateCharacterInventory changed = StartingBag()[0];
            changed.Quantity = 5;
            var newItem = new UpdateCharacterInventory { ItemIDTag = "Bow", Quantity = 1, InSlotNumber = 7, CustomData = "" };

            // Slot 2 is dropped, so a save that got as far as deleting it would show.
            List<UpdateCharacterInventory> bag = StartingBag().Where(i => i.InSlotNumber == 1).ToList();
            bag.AddRange(duplicate switch
            {
                Duplicate.StoredSlotTwiceUnchanged => new[] { unchanged, unchanged },
                Duplicate.StoredSlotUnchangedThenChanged => new[] { unchanged, changed },
                Duplicate.StoredSlotChangedThenUnchanged => new[] { changed, unchanged },
                Duplicate.StoredSlotTwiceChanged => new[] { changed, changed },
                Duplicate.NewSlotTwice => new[] { newItem, newItem },
                _ => throw new ArgumentOutOfRangeException(nameof(duplicate))
            });

            if (write == BagWrite.VendorTrade)
            {
                // It answers a unique violation with a refusal, so the error has to stay one.
                VendorTradeResult result = await VendorTrade(customerGUID, bag);
                Assert.False(result.Success);
                Assert.Equal("bad_request", result.ReasonCode);
            }
            else
            {
                PostgresException error = await Assert.ThrowsAsync<PostgresException>(() => Save(write, customerGUID, bag));
                Assert.Equal(PostgresErrorCodes.UniqueViolation, error.SqlState);
                Assert.Equal("charinventoryitems", error.TableName);
            }

            Assert.Equal(before, await Rows(customerGUID, CharName));
        }

        private static List<UpdateCharacterInventory> StartingBag() => new()
        {
            new() { ItemIDTag = "Sword", Quantity = 1, InSlotNumber = 0, CustomData = "{\"refine\":1}", InstanceId = SwordId },
            new() { ItemIDTag = "Potion", Quantity = 5, InSlotNumber = 1, CustomData = "" },
            new() { ItemIDTag = "Shield", Quantity = 1, InSlotNumber = 2, CustomData = null }
        };

        private async Task Save(BagWrite write, Guid customerGUID, List<UpdateCharacterInventory> bag)
        {
            switch (write)
            {
                case BagWrite.UpdateCharacterInventory:
                    UpdateCharacterInventoryResponse inventory = await Characters().UpdateCharacterInventory(customerGUID, CharName,
                        bag, ownerToken: null);
                    Assert.True(inventory.Success, inventory.ReasonCode);
                    break;

                case BagWrite.UpdateCharacterData:
                    UpdateCharacterDataResponse data = await Characters().UpdateCharacterData(customerGUID, CharName,
                        new List<UpdateCharacterQuest>(), bag, new List<UpdateCharacterStats>(), ownerToken: null);
                    Assert.True(data.Success, data.ReasonCode);
                    break;

                case BagWrite.CommitRewardClaim:
                    UpdateCharacterDataResponse claim = await Characters().CommitRewardClaim(customerGUID, CharName, Guid.NewGuid(),
                        bag, new List<UpdateCharacterQuest>(), "CharacterPersistentData", "{}", ownerToken: null,
                        expectedRevision: (await Character(customerGUID)).EconomyRevision, saveSeq: null);
                    Assert.True(claim.Success, claim.ReasonCode);
                    break;

                case BagWrite.VendorTrade:
                    VendorTradeResult trade = await VendorTrade(customerGUID, bag);
                    Assert.True(trade.Success, trade.ReasonCode);
                    break;

                default:
                    throw new ArgumentOutOfRangeException(nameof(write));
            }
        }

        private async Task<VendorTradeResult> VendorTrade(Guid customerGUID, List<UpdateCharacterInventory> bag)
        {
            (int characterID, long revision) = await Character(customerGUID);
            return await new PlayerShopsRepository(Storage()).VendorTrade(customerGUID, new VendorTradeInput
            {
                OperationId = Guid.NewGuid(),
                CharacterID = characterID,
                ExpectedRevision = revision,
                PostTradeInventory = bag
            }, ownerToken: null);
        }

        private CharactersRepository Characters() => new(Storage(), Microsoft.Extensions.Logging.Abstractions.NullLogger<CharactersRepository>.Instance);

        private Microsoft.Extensions.Options.IOptions<StorageOptions> Storage() => Microsoft.Extensions.Options.Options.Create(
            new StorageOptions { OWSDBBackend = "postgres", OWSDBConnectionString = ConnectionString });

        // Xmin and Ctid change whenever the row is written, even with the values it already had.
        private sealed record StoredRow(string ItemIDTag, int Quantity, int InSlotNumber, string CustomData, string InstanceId,
            string Xmin, string Ctid);

        private async Task<Dictionary<int, StoredRow>> Rows(Guid customerGUID, string charName)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            return (await connection.QueryAsync<StoredRow>(
                @"SELECT CII.ItemIDTag, CII.Quantity, CII.InSlotNumber, CII.CustomData,
                      UPPER(REPLACE(CII.InstanceId::TEXT, '-', '')) AS InstanceId, CII.xmin::TEXT AS Xmin, CII.ctid::TEXT AS Ctid
                  FROM CharInventoryItems CII
                  JOIN CharInventory CI ON CI.CustomerGUID = CII.CustomerGUID AND CI.CharInventoryID = CII.CharInventoryID
                  JOIN Characters C ON C.CustomerGUID = CI.CustomerGUID AND C.CharacterID = CI.CharacterID
                  WHERE C.CustomerGUID = @CustomerGUID AND C.CharName = @CharName",
                new { CustomerGUID = customerGUID, CharName = charName })).ToDictionary(r => r.InSlotNumber);
        }

        private async Task AssertStored(Guid customerGUID, List<UpdateCharacterInventory> bag)
        {
            Assert.Equal(
                bag.OrderBy(i => i.InSlotNumber).Select(i => (i.InSlotNumber, i.ItemIDTag, i.Quantity, i.CustomData, i.InstanceId)),
                (await Rows(customerGUID, CharName)).Values.OrderBy(r => r.InSlotNumber)
                    .Select(r => (r.InSlotNumber, r.ItemIDTag, r.Quantity, r.CustomData, r.InstanceId)));
        }

        private async Task<(int CharacterID, long EconomyRevision)> Character(Guid customerGUID)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            return await connection.QuerySingleAsync<(int, long)>(
                "SELECT CharacterID, EconomyRevision FROM Characters WHERE CustomerGUID = @CustomerGUID AND CharName = @CharName",
                new { CustomerGUID = customerGUID, CharName });
        }

        // Two characters of one customer, each holding StartingBag.
        private async Task<Guid> SeedCharacters()
        {
            Guid customerGUID = Guid.NewGuid();
            await using var connection = new NpgsqlConnection(ConnectionString);
            foreach (string charName in new[] { CharName, OtherCharName })
            {
                int inventoryID = await connection.QuerySingleAsync<int>(
                    @"WITH C AS (
                          INSERT INTO Characters (CustomerGUID, CharName, X, Y, Z, ClassID)
                          VALUES (@CustomerGUID, @CharName, 0, 0, 0, 0)
                          RETURNING CharacterID)
                      INSERT INTO CharInventory (CustomerGUID, CharacterID, InventoryName, InventorySize)
                      SELECT @CustomerGUID, CharacterID, 'Bag', 16 FROM C
                      RETURNING CharInventoryID",
                    new { CustomerGUID = customerGUID, CharName = charName });
                await connection.ExecuteAsync(
                    @"INSERT INTO CharInventoryItems (CustomerGUID, CharInventoryID, ItemIDTag, Quantity, InSlotNumber, CustomData, InstanceId)
                      VALUES (@CustomerGUID, @CharInventoryID, @ItemIDTag, @Quantity, @InSlotNumber, @CustomData, @InstanceId)",
                    StartingBag().Select(i => new
                    {
                        CustomerGUID = customerGUID,
                        CharInventoryID = inventoryID,
                        i.ItemIDTag,
                        i.Quantity,
                        i.InSlotNumber,
                        i.CustomData,
                        InstanceId = i.ParsedInstanceId
                    }));
            }
            return customerGUID;
        }
    }
}
