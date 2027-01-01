using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Dapper;
using Npgsql;
using OWSCharacterPersistence.Requests.Characters;
using OWSData.Models.Composites;
using OWSData.Models.StoredProcs;
using OWSData.Repositories.Implementations.Postgres;
using OWSShared.Implementations;
using OWSShared.Options;
using Xunit;

namespace OWSTests.Database
{
    /// <summary>
    /// CommitRewardClaim saves a quest or dialogue reward's bag, quest rows and claim field together or not at all, and a retry
    /// with the same OperationId replays the committed result instead of writing again. Migrated schema only:
    /// PlayerShopOperations, EconomyRevision, InventorySaveSeq and CharQuests are not in setup.sql.
    /// </summary>
    public class RewardClaimTests : IClassFixture<PostgresTestDatabases>
    {
        private const string CharName = "ClaimTester";
        private const string ClaimField = "CharacterPersistentData";
        private const string ClaimedQuest = "Quest.Id.Tutorial.Main";
        private const string ClaimedJournal = "(Journal=\"WeaponChosen\")";
        private const string OtherQuest = "Quest.Id.Other";
        private const string SavedJournal = "(Journal=\"autosaved\")";

        private readonly PostgresTestDatabases _databases;

        public RewardClaimTests(PostgresTestDatabases databases)
        {
            _databases = databases;
        }

        [PostgresTheory]
        [InlineData(SchemaSource.Migrated)]
        public async Task Claim_WritesBagQuestAndFieldAndBumpsRevision(SchemaSource source)
        {
            Guid customerGUID = await SeedCharacter(source);
            long revision = await Revision(source, customerGUID);

            UpdateCharacterDataResponse result = await Request(source, customerGUID, Guid.NewGuid(), "Bow", revision, saveSeq: 10).Handle();

            Assert.True(result.Success, result.ReasonCode);
            Assert.Equal(revision + 1, result.NewEconomyRevision);
            Assert.Equal(10, result.InventorySaveSeq);
            Assert.Equal(new[] { "Bow" }, await Items(source, customerGUID));
            Assert.Equal("(Journal=\"WeaponChosen\")", await Journal(source, customerGUID));
            Assert.Equal("{\"claims\":[\"Bow\"]}", await Field(source, customerGUID));
            Assert.Equal(revision + 1, await Revision(source, customerGUID));
            Assert.Equal(10, await StoredSaveSeq(source, customerGUID));
        }

        [PostgresTheory]
        [InlineData(SchemaSource.Migrated)]
        public async Task SameOperationSentAgain_ReplaysWithoutWritingAgain(SchemaSource source)
        {
            Guid customerGUID = await SeedCharacter(source);
            long revision = await Revision(source, customerGUID);
            Guid operationId = Guid.NewGuid();
            UpdateCharacterDataResponse first = await Request(source, customerGUID, operationId, "Bow", revision, saveSeq: 10).Handle();

            // The reply was lost and the zone server sends the same claim again, now with a revision that no longer matches.
            UpdateCharacterDataResponse again = await Request(source, customerGUID, operationId, "Sword", revision, saveSeq: 10).Handle();

            Assert.True(first.Success, first.ReasonCode);
            Assert.True(again.Success, again.ReasonCode);
            Assert.Equal(first.NewEconomyRevision, again.NewEconomyRevision);
            Assert.Equal(new[] { "Bow" }, await Items(source, customerGUID));
            Assert.Equal("{\"claims\":[\"Bow\"]}", await Field(source, customerGUID));
            Assert.Equal(revision + 1, await Revision(source, customerGUID));
        }

        [PostgresTheory]
        [InlineData(SchemaSource.Migrated)]
        public async Task StaleRevision_WritesNothing(SchemaSource source)
        {
            Guid customerGUID = await SeedCharacter(source);
            long revision = await Revision(source, customerGUID);

            UpdateCharacterDataResponse result = await Request(source, customerGUID, Guid.NewGuid(), "Bow", revision + 1, saveSeq: 10).Handle();

            Assert.False(result.Success);
            Assert.Equal("stale_revision", result.ReasonCode);
            Assert.Equal(revision, result.NewEconomyRevision);
            await AssertNothingWritten(source, customerGUID, revision);
        }

        [PostgresTheory]
        [InlineData(SchemaSource.Migrated)]
        public async Task MissingRevision_WritesNothing(SchemaSource source)
        {
            Guid customerGUID = await SeedCharacter(source);
            long revision = await Revision(source, customerGUID);

            UpdateCharacterDataResponse result = await Request(source, customerGUID, Guid.NewGuid(), "Bow", null, saveSeq: 10).Handle();

            Assert.False(result.Success);
            Assert.Equal("revision_required", result.ReasonCode);
            await AssertNothingWritten(source, customerGUID, revision);
        }

        [PostgresTheory]
        [InlineData(SchemaSource.Migrated)]
        public async Task SupersededSaveSeq_WritesNothing(SchemaSource source)
        {
            Guid customerGUID = await SeedCharacter(source);
            Assert.True((await Characters(source).UpdateCharacterInventory(customerGUID, CharName, Bag("OldShield"), null, saveSeq: 20)).Success);
            long revision = await Revision(source, customerGUID);

            UpdateCharacterDataResponse result = await Request(source, customerGUID, Guid.NewGuid(), "Bow", revision, saveSeq: 10).Handle();

            Assert.False(result.Success);
            Assert.Equal("superseded", result.ReasonCode);
            await AssertNothingWritten(source, customerGUID, revision);
            Assert.Equal(20, await StoredSaveSeq(source, customerGUID));
        }

        [PostgresTheory]
        [InlineData(SchemaSource.Migrated)]
        public async Task RefusedOperation_CanBeSentAgainAndCommit(SchemaSource source)
        {
            // A refusal records nothing, so the same OperationId still commits once the revision is right.
            Guid customerGUID = await SeedCharacter(source);
            long revision = await Revision(source, customerGUID);
            Guid operationId = Guid.NewGuid();

            UpdateCharacterDataResponse refused = await Request(source, customerGUID, operationId, "Bow", revision + 1, saveSeq: 10).Handle();
            UpdateCharacterDataResponse committed = await Request(source, customerGUID, operationId, "Bow", revision, saveSeq: 10).Handle();

            Assert.Equal("stale_revision", refused.ReasonCode);
            Assert.True(committed.Success, committed.ReasonCode);
            Assert.Equal(new[] { "Bow" }, await Items(source, customerGUID));
        }

        [PostgresTheory]
        [InlineData(SchemaSource.Migrated, "CharInventoryItems")]
        [InlineData(SchemaSource.Migrated, "CharQuests")]
        [InlineData(SchemaSource.Migrated, "CustomCharacterData")]
        [InlineData(SchemaSource.Migrated, "PlayerShopOperations")]
        public async Task QuestCompletionThatFailsOnAnyWrite_KeepsNothing_AndTheResendPaysOnce(SchemaSource source, string failingTable)
        {
            Guid customerGUID = await SeedCharacter(source);
            long revision = await Revision(source, customerGUID);
            CommitRewardClaimRequest completion = Request(source, customerGUID, Guid.NewGuid(), "Potion", revision, saveSeq: 10);

            await using var connection = new NpgsqlConnection(_databases.ConnectionString(source));
            await connection.ExecuteAsync($@"CREATE FUNCTION reject_claim_write() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN RAISE EXCEPTION 'claim write failed'; END; $$;
                CREATE TRIGGER reject_claim_write BEFORE INSERT OR UPDATE ON {failingTable}
                FOR EACH ROW WHEN (NEW.CustomerGUID = '{customerGUID}') EXECUTE FUNCTION reject_claim_write()");
            UpdateCharacterDataResponse failed;
            try
            {
                failed = await completion.Handle();
            }
            finally
            {
                await connection.ExecuteAsync("DROP FUNCTION reject_claim_write() CASCADE");
            }

            Assert.False(failed.Success);
            Assert.Equal("error", failed.ReasonCode);
            await AssertNothingWritten(source, customerGUID, revision);

            UpdateCharacterDataResponse resent = await completion.Handle();
            UpdateCharacterDataResponse again = await completion.Handle();

            Assert.True(resent.Success, resent.ReasonCode);
            Assert.True(again.Success, again.ReasonCode);
            Assert.Equal(resent.NewEconomyRevision, again.NewEconomyRevision);
            Assert.Equal(new[] { "Potion" }, await Items(source, customerGUID));
            Assert.Equal(ClaimedJournal, await Journal(source, customerGUID));
            Assert.Equal("{\"claims\":[\"Potion\"]}", await Field(source, customerGUID));
            Assert.Equal(revision + 1, await Revision(source, customerGUID));
        }

        [PostgresTheory]
        [InlineData(SchemaSource.Migrated)]
        public async Task DialogueItemWithoutQuestRows_WritesTheBagAndTheClaim(SchemaSource source)
        {
            Guid customerGUID = await SeedCharacter(source);
            long revision = await Revision(source, customerGUID);
            CommitRewardClaimRequest item = Request(source, customerGUID, Guid.NewGuid(), "Potion", revision, saveSeq: 10);
            item.CharacterQuests = new List<UpdateCharacterQuest>();

            UpdateCharacterDataResponse result = await item.Handle();

            Assert.True(result.Success, result.ReasonCode);
            Assert.Equal(new[] { "Potion" }, await Items(source, customerGUID));
            Assert.Null(await Journal(source, customerGUID));
            Assert.Equal("{\"claims\":[\"Potion\"]}", await Field(source, customerGUID));
            Assert.Equal(revision + 1, await Revision(source, customerGUID));
        }

        [PostgresTheory]
        [InlineData(SchemaSource.Migrated)]
        public async Task MissingSection_IsBadRequest(SchemaSource source)
        {
            Guid customerGUID = await SeedCharacter(source);
            long revision = await Revision(source, customerGUID);
            CommitRewardClaimRequest request = Request(source, customerGUID, Guid.NewGuid(), "Bow", revision, saveSeq: 10);
            request.Inventory = null;

            UpdateCharacterDataResponse result = await request.Handle();

            Assert.False(result.Success);
            Assert.Equal("bad_request", result.ReasonCode);
            await AssertNothingWritten(source, customerGUID, revision);
        }

        [PostgresTheory]
        [InlineData(SchemaSource.Migrated)]
        public async Task OlderCombinedSaveAfterAClaim_KeepsTheClaimedJournalAndWritesTheRest(SchemaSource source)
        {
            // The claim carries one quest and no stats, so the older combined save it outranks still has the newest of
            // everything else: only the claimed quest is held back.
            Guid customerGUID = await SeedCharacter(source);
            long revision = await Revision(source, customerGUID);
            Assert.True((await Request(source, customerGUID, Guid.NewGuid(), "Bow", revision, saveSeq: 10).Handle()).Success);

            UpdateCharacterDataResponse older = await CombinedSave(source, customerGUID, level: 7, saveSeq: 9);

            Assert.True(older.Success, older.ErrorMessage);
            Assert.Equal("superseded", older.ReasonCode);
            Assert.Equal(new[] { "Bow" }, await Items(source, customerGUID));
            Assert.Equal(ClaimedJournal, await Journal(source, customerGUID));
            Assert.Equal(SavedJournal, await Journal(source, customerGUID, OtherQuest));
            Assert.Equal(7, await Level(source, customerGUID));
        }

        [PostgresTheory]
        [InlineData(SchemaSource.Migrated)]
        public async Task NewerCombinedSaveAfterAClaim_WritesTheClaimedQuestToo(SchemaSource source)
        {
            Guid customerGUID = await SeedCharacter(source);
            long revision = await Revision(source, customerGUID);
            Assert.True((await Request(source, customerGUID, Guid.NewGuid(), "Bow", revision, saveSeq: 10).Handle()).Success);

            UpdateCharacterDataResponse newer = await CombinedSave(source, customerGUID, level: 7, saveSeq: 11);

            Assert.True(newer.Success, newer.ErrorMessage);
            Assert.Equal("", newer.ReasonCode);
            Assert.Equal(SavedJournal, await Journal(source, customerGUID));
            Assert.Equal(7, await Level(source, customerGUID));
        }

        [PostgresTheory]
        [InlineData(SchemaSource.Migrated)]
        public async Task CombinedSaveWithoutSaveSeqAfterAClaim_StillOverwrites(SchemaSource source)
        {
            // Only numbered saves are ordered, as for the bag.
            Guid customerGUID = await SeedCharacter(source);
            long revision = await Revision(source, customerGUID);
            Assert.True((await Request(source, customerGUID, Guid.NewGuid(), "Bow", revision, saveSeq: 10).Handle()).Success);

            Assert.True((await CombinedSave(source, customerGUID, level: 7, saveSeq: null)).Success);

            Assert.Equal(SavedJournal, await Journal(source, customerGUID));
        }

        [PostgresTheory]
        [InlineData(SchemaSource.Migrated)]
        public async Task ClaimedQuest_FollowsTheOwnerRules(SchemaSource source)
        {
            // Two owners are not compared by SaveSeq. The replaced owner's late save has the higher number and still
            // leaves the current owner's claimed quest alone; the next owner starts lower and writes it.
            Guid customerGUID = await SeedCharacter(source);
            Guid firstToken = (await Owners(source).ClaimByName(customerGUID, CharName, 1)).OwnerToken;
            ClaimCharacterResult second = await Owners(source).ClaimByName(customerGUID, CharName, 2);
            Assert.True(second.HandoverSeconds > 0);
            long revision = await Revision(source, customerGUID);
            Assert.True((await Request(source, customerGUID, Guid.NewGuid(), "Bow", revision, saveSeq: 500, second.OwnerToken).Handle()).Success);

            UpdateCharacterDataResponse replaced = await CombinedSave(source, customerGUID, level: 4, saveSeq: 9000, firstToken);

            Assert.True(replaced.Success, replaced.ErrorMessage);
            Assert.Equal(ClaimedJournal, await Journal(source, customerGUID));

            await ExpireHandover(source, customerGUID); // one handover at a time
            Guid thirdToken = (await Owners(source).ClaimByName(customerGUID, CharName, 3)).OwnerToken;
            UpdateCharacterDataResponse next = await CombinedSave(source, customerGUID, level: 7, saveSeq: 20, thirdToken);

            Assert.True(next.Success, next.ErrorMessage);
            Assert.Equal(SavedJournal, await Journal(source, customerGUID));
            Assert.Equal(7, await Level(source, customerGUID));
        }

        [PostgresTheory]
        [InlineData(SchemaSource.Migrated)]
        public async Task ClaimOlderThanACombinedSaveWhoseBagWasRefused_IsSuperseded(SchemaSource source)
        {
            // The refused bag left InventorySaveSeq alone, so only the quests' own order shows that the claim is older.
            Guid customerGUID = await SeedCharacter(source);
            long revision = await Revision(source, customerGUID);
            UpdateCharacterDataResponse newer = await CombinedSave(source, customerGUID, level: 7, saveSeq: 11, expectedRevision: revision + 1);
            Assert.Equal("stale_revision", newer.ReasonCode);

            UpdateCharacterDataResponse result = await Request(source, customerGUID, Guid.NewGuid(), "Bow", revision, saveSeq: 10).Handle();

            Assert.False(result.Success);
            Assert.Equal("superseded", result.ReasonCode);
            Assert.Equal(new[] { "OldShield" }, await Items(source, customerGUID));
            Assert.Equal(SavedJournal, await Journal(source, customerGUID));
            Assert.Null(await Field(source, customerGUID));
            Assert.Equal(revision, await Revision(source, customerGUID));
        }

        // A combined save of the claimed quest's other journal, a second quest and a level.
        private Task<UpdateCharacterDataResponse> CombinedSave(SchemaSource source, Guid customerGUID, int level, long? saveSeq,
            Guid? ownerToken = null, long? expectedRevision = null)
        {
            var request = new UpdateCharacterDataRequest
            {
                CharacterName = CharName,
                OwnerToken = ownerToken,
                CharQuests = new List<UpdateCharacterQuest>
                {
                    new() { QuestIDTag = ClaimedQuest, QuestJournalTagContainer = SavedJournal, CustomData = "" },
                    new() { QuestIDTag = OtherQuest, QuestJournalTagContainer = SavedJournal, CustomData = "" }
                },
                CharInventory = Bag("AutosaveBag"),
                CharStats = new List<UpdateCharacterStats> { new() { StatIdentifier = "BaseLevel", Value = level } },
                ExpectedRevision = expectedRevision,
                SaveSeq = saveSeq
            };
            request.SetData(Characters(source), new HeaderCustomerGUID { CustomerGUID = customerGUID }, new EconomyOptions());
            return request.Handle();
        }

        private async Task AssertNothingWritten(SchemaSource source, Guid customerGUID, long revision)
        {
            Assert.Equal(new[] { "OldShield" }, await Items(source, customerGUID));
            Assert.Null(await Journal(source, customerGUID));
            Assert.Null(await Field(source, customerGUID));
            Assert.Equal(revision, await Revision(source, customerGUID));
        }

        private CommitRewardClaimRequest Request(SchemaSource source, Guid customerGUID, Guid operationId, string item,
            long? expectedRevision, long? saveSeq, Guid? ownerToken = null)
        {
            var request = new CommitRewardClaimRequest
            {
                CharacterName = CharName,
                OwnerToken = ownerToken,
                OperationId = operationId,
                ExpectedRevision = expectedRevision,
                SaveSeq = saveSeq,
                Inventory = Bag(item),
                CharacterQuests = new List<UpdateCharacterQuest>
                {
                    new() { QuestIDTag = ClaimedQuest, QuestJournalTagContainer = ClaimedJournal, CustomData = "" }
                },
                CustomFieldName = ClaimField,
                FieldValue = $"{{\"claims\":[\"{item}\"]}}"
            };
            request.SetData(Characters(source), new HeaderCustomerGUID { CustomerGUID = customerGUID });
            return request;
        }

        private StorageOptions Storage(SchemaSource source) =>
            new() { OWSDBBackend = "postgres", OWSDBConnectionString = _databases.ConnectionString(source) };

        private CharactersRepository Characters(SchemaSource source) => new(Microsoft.Extensions.Options.Options.Create(Storage(source)), Microsoft.Extensions.Logging.Abstractions.NullLogger<CharactersRepository>.Instance);

        private CharacterOwnersRepository Owners(SchemaSource source) => new(Microsoft.Extensions.Options.Options.Create(Storage(source)));

        private async Task ExpireHandover(SchemaSource source, Guid customerGUID)
        {
            await using var connection = new NpgsqlConnection(_databases.ConnectionString(source));
            await connection.ExecuteAsync(@"UPDATE CharacterOwners SET PreviousOwnerUntil = NOW() - INTERVAL '1 second'
                WHERE CustomerGUID = @CustomerGUID", new { CustomerGUID = customerGUID });
        }

        private static List<UpdateCharacterInventory> Bag(string item) =>
            new() { new UpdateCharacterInventory { ItemIDTag = item, Quantity = 1, InSlotNumber = 0, CustomData = "" } };

        // A character with one bag item, no quests, no custom data and no owner.
        private async Task<Guid> SeedCharacter(SchemaSource source)
        {
            Guid customerGUID = Guid.NewGuid();
            await using var connection = new NpgsqlConnection(_databases.ConnectionString(source));
            await connection.ExecuteAsync(
                @"WITH C AS (
                      INSERT INTO Characters (CustomerGUID, CharName, X, Y, Z, ClassID)
                      VALUES (@CustomerGUID, @CharName, 0, 0, 0, 0)
                      RETURNING CharacterID),
                  I AS (
                      INSERT INTO CharInventory (CustomerGUID, CharacterID, InventoryName, InventorySize)
                      SELECT @CustomerGUID, CharacterID, 'Bag', 16 FROM C
                      RETURNING CharInventoryID)
                  INSERT INTO CharInventoryItems (CustomerGUID, CharInventoryID, ItemIDTag, Quantity, InSlotNumber, CustomData)
                  SELECT @CustomerGUID, CharInventoryID, 'OldShield', 1, 0, '' FROM I",
                new { CustomerGUID = customerGUID, CharName });
            return customerGUID;
        }

        private async Task<long> Revision(SchemaSource source, Guid customerGUID)
        {
            await using var connection = new NpgsqlConnection(_databases.ConnectionString(source));
            return await connection.QuerySingleAsync<long>(
                "SELECT EconomyRevision FROM Characters WHERE CustomerGUID = @CustomerGUID AND CharName = @CharName",
                new { CustomerGUID = customerGUID, CharName });
        }

        private async Task<long> StoredSaveSeq(SchemaSource source, Guid customerGUID)
        {
            await using var connection = new NpgsqlConnection(_databases.ConnectionString(source));
            return await connection.QuerySingleAsync<long>(
                "SELECT InventorySaveSeq FROM Characters WHERE CustomerGUID = @CustomerGUID AND CharName = @CharName",
                new { CustomerGUID = customerGUID, CharName });
        }

        private async Task<string[]> Items(SchemaSource source, Guid customerGUID)
        {
            await using var connection = new NpgsqlConnection(_databases.ConnectionString(source));
            return (await connection.QueryAsync<string>(
                "SELECT ItemIDTag FROM CharInventoryItems WHERE CustomerGUID = @CustomerGUID ORDER BY InSlotNumber",
                new { CustomerGUID = customerGUID })).ToArray();
        }

        private async Task<string> Journal(SchemaSource source, Guid customerGUID, string questIDTag = ClaimedQuest)
        {
            await using var connection = new NpgsqlConnection(_databases.ConnectionString(source));
            return await connection.QuerySingleOrDefaultAsync<string>(
                "SELECT QuestJournalTagContainer FROM CharQuests WHERE CustomerGUID = @CustomerGUID AND QuestIDTag = @QuestIDTag",
                new { CustomerGUID = customerGUID, QuestIDTag = questIDTag });
        }

        private async Task<int> Level(SchemaSource source, Guid customerGUID)
        {
            await using var connection = new NpgsqlConnection(_databases.ConnectionString(source));
            return await connection.QuerySingleAsync<int>(
                "SELECT Value FROM CharStats WHERE CustomerGUID = @CustomerGUID AND StatIdentifier = 'BaseLevel'",
                new { CustomerGUID = customerGUID });
        }

        private async Task<string> Field(SchemaSource source, Guid customerGUID)
        {
            await using var connection = new NpgsqlConnection(_databases.ConnectionString(source));
            return await connection.QuerySingleOrDefaultAsync<string>(
                "SELECT FieldValue FROM CustomCharacterData WHERE CustomerGUID = @CustomerGUID AND CustomFieldName = @ClaimField",
                new { CustomerGUID = customerGUID, ClaimField });
        }
    }
}
