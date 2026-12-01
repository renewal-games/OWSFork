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
    /// CommitRewardClaim saves a dialogue reward's bag, quest rows and claim field together or not at all, and a retry
    /// with the same OperationId replays the committed result instead of writing again. Migrated schema only:
    /// PlayerShopOperations, EconomyRevision, InventorySaveSeq and CharQuests are not in setup.sql.
    /// </summary>
    public class RewardClaimTests : IClassFixture<PostgresTestDatabases>
    {
        private const string CharName = "ClaimTester";
        private const string ClaimField = "CharacterPersistentData";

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

        private async Task AssertNothingWritten(SchemaSource source, Guid customerGUID, long revision)
        {
            Assert.Equal(new[] { "OldShield" }, await Items(source, customerGUID));
            Assert.Null(await Journal(source, customerGUID));
            Assert.Null(await Field(source, customerGUID));
            Assert.Equal(revision, await Revision(source, customerGUID));
        }

        private CommitRewardClaimRequest Request(SchemaSource source, Guid customerGUID, Guid operationId, string item,
            long? expectedRevision, long? saveSeq)
        {
            var request = new CommitRewardClaimRequest
            {
                CharacterName = CharName,
                OperationId = operationId,
                ExpectedRevision = expectedRevision,
                SaveSeq = saveSeq,
                Inventory = Bag(item),
                CharacterQuests = new List<UpdateCharacterQuest>
                {
                    new() { QuestIDTag = "Quest.Id.Tutorial.Main", QuestJournalTagContainer = "(Journal=\"WeaponChosen\")", CustomData = "" }
                },
                CustomFieldName = ClaimField,
                FieldValue = $"{{\"claims\":[\"{item}\"]}}"
            };
            request.SetData(Characters(source), new HeaderCustomerGUID { CustomerGUID = customerGUID });
            return request;
        }

        private StorageOptions Storage(SchemaSource source) =>
            new() { OWSDBBackend = "postgres", OWSDBConnectionString = _databases.ConnectionString(source) };

        private CharactersRepository Characters(SchemaSource source) => new(Microsoft.Extensions.Options.Options.Create(Storage(source)));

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

        private async Task<string> Journal(SchemaSource source, Guid customerGUID)
        {
            await using var connection = new NpgsqlConnection(_databases.ConnectionString(source));
            return await connection.QuerySingleOrDefaultAsync<string>(
                "SELECT QuestJournalTagContainer FROM CharQuests WHERE CustomerGUID = @CustomerGUID",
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
