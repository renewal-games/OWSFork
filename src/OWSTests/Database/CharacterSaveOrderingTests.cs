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
    /// Stats, quests and abilities saves upsert only the keys they carry, under the character row lock. The lock orders
    /// the writes but not the snapshots: a save built first (A) that reaches the lock after a newer one (B) has committed
    /// used to put back A's older values, with the same valid owner token and zone. These saves are A arriving late,
    /// whether it was slow to reach the database, a timed-out request that still went through, or a retry. Each key now
    /// keeps the version of the save that wrote it (owner token, the caller's SaveSequence if any, and when the request
    /// was received), so A loses on the keys B wrote and still writes the keys B did not carry. Issue #247. Migrated
    /// schema only: setup.sql alone has none of these tables.
    /// </summary>
    public class CharacterSaveOrderingTests : IClassFixture<PostgresTestDatabases>
    {
        private const string CharName = "OrderTester";
        private const int OwningZone = 201;
        private const SchemaSource Source = SchemaSource.Migrated;

        private readonly PostgresTestDatabases _databases;

        public CharacterSaveOrderingTests(PostgresTestDatabases databases) => _databases = databases;

        [PostgresFact]
        public async Task OlderStatsSave_ArrivingAfterANewerOne_KeepsTheNewerValue()
        {
            (Guid customerGUID, Guid token) = await SeedOwnedCharacter(sequencedSaves: true);

            await AssertSaved(Stats(customerGUID, token, 2, ("Strength", 11)));
            await AssertSaved(Stats(customerGUID, token, 1, ("Strength", 10)));

            Assert.Equal(11, await Stat(customerGUID, "Strength"));
        }

        [PostgresFact]
        public async Task OlderStatsSave_StillWritesTheStatsTheNewerOneDidNotCarry()
        {
            (Guid customerGUID, Guid token) = await SeedOwnedCharacter(sequencedSaves: true);

            await AssertSaved(Stats(customerGUID, token, 2, ("Strength", 11)));
            await AssertSaved(Stats(customerGUID, token, 1, ("Strength", 10), ("Agility", 3)));

            Assert.Equal(11, await Stat(customerGUID, "Strength"));
            Assert.Equal(3, await Stat(customerGUID, "Agility"));
        }

        [PostgresFact]
        public async Task Retries_KeepTheirNumberAndChangeNothingOnceANewerSaveLanded()
        {
            (Guid customerGUID, Guid token) = await SeedOwnedCharacter(sequencedSaves: true);

            await AssertSaved(Stats(customerGUID, token, 1, ("Strength", 10)));
            await AssertSaved(Stats(customerGUID, token, 2, ("Strength", 11)));
            // A timed-out first attempt of each that went through after all, then the client's retries.
            await AssertSaved(Stats(customerGUID, token, 1, ("Strength", 10)));
            await AssertSaved(Stats(customerGUID, token, 2, ("Strength", 11)));
            await AssertSaved(Stats(customerGUID, token, 1, ("Strength", 10)));

            Assert.Equal(11, await Stat(customerGUID, "Strength"));
        }

        // Today's zone server sends no SaveSequence. Its saves are ordered by when this service received them: A was
        // received (its request built) first, B second; B reaches the lock and commits first, then A arrives.
        [PostgresFact]
        public async Task TodaysClient_StatsSaveReceivedFirstButWrittenLast_KeepsTheNewerValue()
        {
            (Guid customerGUID, Guid token) = await SeedOwnedCharacter(sequencedSaves: false);

            UpdateCharacterStatsRequest a = Stats(customerGUID, token, null, ("Strength", 10), ("Agility", 3));
            UpdateCharacterStatsRequest b = Stats(customerGUID, token, null, ("Strength", 11));
            await AssertSaved(b);
            await AssertSaved(a);

            Assert.Equal(11, await Stat(customerGUID, "Strength"));
            Assert.Equal(3, await Stat(customerGUID, "Agility"));
        }

        [PostgresFact]
        public async Task TodaysClient_QuestAndAbilitySavesReceivedFirstButWrittenLast_KeepTheNewerValues()
        {
            (Guid customerGUID, Guid token) = await SeedOwnedCharacter(sequencedSaves: false);

            UpdateCharacterQuestsRequest questsA = Quests(customerGUID, token, null, ("Quest.Main", "step1"), ("Quest.Side", "side1"));
            UpdateCharacterAbilitiesRequest abilitiesA = Abilities(customerGUID, token, null, ("Ability.Fireball", 4), ("Ability.Frost", 1));
            UpdateCharacterQuestsRequest questsB = Quests(customerGUID, token, null, ("Quest.Main", "step2"));
            UpdateCharacterAbilitiesRequest abilitiesB = Abilities(customerGUID, token, null, ("Ability.Fireball", 5));
            await AssertSaved(questsB);
            await AssertSaved(abilitiesB);
            await AssertSaved(questsA);
            await AssertSaved(abilitiesA);

            Assert.Equal("step2", await Journal(customerGUID, "Quest.Main"));
            Assert.Equal("side1", await Journal(customerGUID, "Quest.Side"));
            Assert.Equal(5, await AbilityLevel(customerGUID, "Ability.Fireball"));
            Assert.Equal(1, await AbilityLevel(customerGUID, "Ability.Frost"));
        }

        [PostgresFact]
        public async Task TodaysClient_SavesInReceiptOrder_AllLand()
        {
            (Guid customerGUID, Guid token) = await SeedOwnedCharacter(sequencedSaves: false);

            await AssertSaved(Stats(customerGUID, token, null, ("Strength", 11)));
            await AssertSaved(Stats(customerGUID, token, null, ("Strength", 10)));
            await AssertSaved(Stats(customerGUID, token, 0, ("Strength", 12)));

            Assert.Equal(12, await Stat(customerGUID, "Strength"));
        }

        // A token claimed with SequencedSaves cannot slip an unnumbered save in among its numbered ones.
        [PostgresFact]
        public async Task SequencedToken_ItsSavesWithoutASequenceAreRefusedAndWriteNothing()
        {
            (Guid customerGUID, Guid token) = await SeedOwnedCharacter(sequencedSaves: true);
            await AssertSaved(Stats(customerGUID, token, 1, ("Strength", 10)));

            await AssertRequired(await Stats(customerGUID, token, null, ("Strength", 1), ("Agility", 1)).Handle());
            await AssertRequired(await Quests(customerGUID, token, null, ("Quest.Main", "unordered")).Handle());
            await AssertRequired(await Abilities(customerGUID, token, null, ("Ability.Fireball", 1)).Handle());
            UpdateCharacterDataResponse combined = await CharacterData(customerGUID, token, null, ("Strength", 1), ("Quest.Main", "unordered")).Handle();
            Assert.False(combined.Success);
            Assert.Equal("save_sequence_required", combined.ReasonCode);

            Assert.Equal(10, await Stat(customerGUID, "Strength"));
            Assert.Null(await Stat(customerGUID, "Agility"));
            Assert.Null(await Journal(customerGUID, "Quest.Main"));
            Assert.Null(await AbilityLevel(customerGUID, "Ability.Fireball"));

            // The mode belongs to the token: the next owner, claimed without SequencedSaves, saves without numbers.
            Guid newToken = (await Owners().ClaimByName(customerGUID, CharName, OwningZone)).OwnerToken;
            await AssertSaved(Stats(customerGUID, newToken, null, ("Strength", 12)));
            Assert.Equal(12, await Stat(customerGUID, "Strength"));
        }

        // A token claimed without SequencedSaves is ordered by receipt for its whole life. A writer of its zone server
        // that already sends numbers changes nothing for the others: a quest or ability patch, or a combined save's bag,
        // already on its way is still written, not refused.
        [PostgresFact]
        public async Task ReceiptOrderedToken_ANumberedSaveDoesNotGetItsOtherWritersSavesRefused()
        {
            (Guid customerGUID, Guid token) = await SeedOwnedCharacter(sequencedSaves: false);

            await AssertSaved(Stats(customerGUID, token, 5, ("Strength", 10)));
            await AssertSaved(Quests(customerGUID, token, null, ("Quest.Side", "side1")));
            await AssertSaved(Abilities(customerGUID, token, null, ("Ability.Frost", 1)));
            UpdateCharacterDataResponse combined = await CharacterData(customerGUID, token, null, ("Agility", 4), ("Quest.Main", "step1"), Bag("NewBag"), saveSeq: 3).Handle();
            Assert.True(combined.Success, combined.ErrorMessage);
            Assert.Equal("", combined.ReasonCode);

            Assert.Equal(10, await Stat(customerGUID, "Strength"));
            Assert.Equal(4, await Stat(customerGUID, "Agility"));
            Assert.Equal("side1", await Journal(customerGUID, "Quest.Side"));
            Assert.Equal("step1", await Journal(customerGUID, "Quest.Main"));
            Assert.Equal(1, await AbilityLevel(customerGUID, "Ability.Frost"));
            Assert.Equal(new[] { "NewBag" }, await Items(customerGUID));
            Assert.Equal(3, await StoredSaveSeq(customerGUID));

            // Its numbers are not used: a later-received save with a lower one still wins, by receipt.
            await AssertSaved(Stats(customerGUID, token, 1, ("Strength", 11)));
            Assert.Equal(11, await Stat(customerGUID, "Strength"));
        }

        // Turning sequencing on at a handover: the replaced owner keeps the receipt order it was claimed with, so its last
        // unnumbered saves still land (on keys the new owner has not written), while the new owner must number its own.
        [PostgresFact]
        public async Task Handover_FromAReceiptOrderedToASequencedOwner_KeepsEachTokensMode()
        {
            (Guid customerGUID, Guid oldToken) = await SeedOwnedCharacter(sequencedSaves: false);
            await AssertSaved(Stats(customerGUID, oldToken, null, ("Strength", 5)));

            ClaimCharacterResult claim = await Owners().ClaimByName(customerGUID, CharName, OwningZone, sequencedSaves: true);
            Assert.True(claim.Success, claim.ErrorMessage);
            Assert.True(claim.SequencedSaves);
            Assert.True(claim.HandoverSeconds > 0);
            Guid newToken = claim.OwnerToken;

            await AssertSaved(Stats(customerGUID, newToken, 1, ("Strength", 6)));
            await AssertSaved(Stats(customerGUID, oldToken, null, ("Strength", 4), ("Agility", 9)));
            await AssertSaved(Quests(customerGUID, oldToken, null, ("Quest.Side", "side1")));
            await AssertRequired(await Stats(customerGUID, newToken, null, ("Strength", 1)).Handle());

            Assert.Equal(6, await Stat(customerGUID, "Strength"));
            Assert.Equal(9, await Stat(customerGUID, "Agility"));
            Assert.Equal("side1", await Journal(customerGUID, "Quest.Side"));
        }

        // The order snapshots were built in, not the order they reach this service. B (built second, Strength 11) is
        // delivered and written before A (built first, Strength 10, plus Agility) has even been received. Receipt order
        // cannot tell, so only a token claimed with SequencedSaves keeps B's Strength; A's Agility lands either way.
        [PostgresFact]
        public async Task SaveBuiltFirstButDeliveredAfterANewerOne_LosesOnlyWithSequencedSaves()
        {
            (Guid customerGUID, Guid token) = await SeedOwnedCharacter(sequencedSaves: true);
            await AssertSaved(Stats(customerGUID, token, 2, ("Strength", 11)));
            await AssertSaved(Stats(customerGUID, token, 1, ("Strength", 10), ("Agility", 3)));
            Assert.Equal(11, await Stat(customerGUID, "Strength"));
            Assert.Equal(3, await Stat(customerGUID, "Agility"));

            (customerGUID, token) = await SeedOwnedCharacter(sequencedSaves: false);
            await AssertSaved(Stats(customerGUID, token, 2, ("Strength", 11)));
            await AssertSaved(Stats(customerGUID, token, 1, ("Strength", 10), ("Agility", 3)));
            Assert.Equal(10, await Stat(customerGUID, "Strength"));
            Assert.Equal(3, await Stat(customerGUID, "Agility"));
        }

        // The zone server's own request bodies, read as model binding reads them: the claim SSGameMode::ClaimCharacter
        // posts (its CharacterName form, as in PIE; the ticket form takes the same SequencedSaves), and the stats, quest
        // and ability saves SSPlayerCharacterPersistenceComponent builds once UOWSPlayerControllerComponent::WithOwnerToken
        // has stamped OwnerToken. A sequenced zone server adds SequencedSaves to the claim, and to each save a SaveSequence
        // from one counter, taken when the snapshot is built. A is built first and B second; B is delivered and written
        // first, then A, then A again as a retry with the same numbers. B keeps the keys both carry and A's other keys land.
        [PostgresFact]
        public async Task ZoneServerBodies_DeliveredNewestFirst_KeepTheNewerSharedKeys_AndTheOlderOnes()
        {
            Guid customerGUID = await SeedCharacter();
            var header = new HeaderCustomerGUID { CustomerGUID = customerGUID };

            var claim = Bind<ClaimCharacterRequest>("{\"characterName\":\"" + CharName + "\",\"mapInstanceID\":" + OwningZone + ",\"sequencedSaves\":true}");
            claim.SetData(Owners(), header);
            var claimed = Assert.IsType<ClaimCharacterResult>(Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(await claim.Handle()).Value);
            Assert.True(claimed.Success, claimed.ErrorMessage);
            Guid token = claimed.OwnerToken;

            // Snapshot order: A's three saves take 1-3, B's take 4-6.
            string StatsBody(long sequence, string stats) =>
                "{\"characterName\":\"" + CharName + "\",\"characterStats\":[" + stats + "],\"OwnerToken\":\"" + token + "\",\"SaveSequence\":" + sequence + "}";
            string QuestsBody(long sequence, string quests) =>
                "{\"characterName\":\"" + CharName + "\",\"characterQuests\":[" + quests + "],\"OwnerToken\":\"" + token + "\",\"SaveSequence\":" + sequence + "}";
            string AbilitiesBody(long sequence, string abilities) =>
                "{\"characterName\":\"" + CharName + "\",\"characterAbilities\":[" + abilities + "],\"OwnerToken\":\"" + token + "\",\"SaveSequence\":" + sequence + "}";
            static string StatJson(string id, int value) => "{\"statIdentifier\":\"" + id + "\",\"value\":" + value + "}";
            static string QuestJson(string id, string journal) =>
                "{\"questIDTag\":\"" + id + "\",\"questJournalTagContainer\":\"" + journal + "\",\"customData\":\"\",\"questClassName\":\"\"}";
            static string AbilityJson(string id, int level) =>
                "{\"abilityIDTag\":\"" + id + "\",\"currentAbilityLevel\":" + level + ",\"actualAbilityLevel\":" + level + ",\"customData\":\"\"}";

            string[] a =
            {
                StatsBody(1, StatJson("Strength", 10) + "," + StatJson("Agility", 3)),
                QuestsBody(2, QuestJson("Quest.Main", "Step1") + "," + QuestJson("Quest.Side", "Started")),
                AbilitiesBody(3, AbilityJson("Ability.Fire", 1) + "," + AbilityJson("Ability.Ice", 2))
            };
            string[] b =
            {
                StatsBody(4, StatJson("Strength", 11)),
                QuestsBody(5, QuestJson("Quest.Main", "Step2")),
                AbilitiesBody(6, AbilityJson("Ability.Fire", 2))
            };

            foreach (string body in b.Concat(a).Concat(a))
            {
                AssertWritten(await SendZoneServerSave(body, header));
            }

            Assert.Equal(11, await Stat(customerGUID, "Strength"));
            Assert.Equal(3, await Stat(customerGUID, "Agility"));
            Assert.Equal("Step2", await Journal(customerGUID, "Quest.Main"));
            Assert.Equal("Started", await Journal(customerGUID, "Quest.Side"));
            Assert.Equal(2, await AbilityLevel(customerGUID, "Ability.Fire"));
            Assert.Equal(2, await AbilityLevel(customerGUID, "Ability.Ice"));

            // The same bodies without the sequence fields, as today's zone server sends them: the token is ordered by
            // receipt, so A, received last, puts Strength back to 10 (the client half of issue #247 is still open).
            customerGUID = await SeedCharacter();
            header = new HeaderCustomerGUID { CustomerGUID = customerGUID };
            claim = Bind<ClaimCharacterRequest>("{\"characterName\":\"" + CharName + "\",\"mapInstanceID\":" + OwningZone + "}");
            claim.SetData(Owners(), header);
            claimed = Assert.IsType<ClaimCharacterResult>(Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(await claim.Handle()).Value);
            Assert.True(claimed.Success, claimed.ErrorMessage);
            string Today(string body) => body.Replace(token.ToString(), claimed.OwnerToken.ToString())
                .Replace(",\"SaveSequence\":", ",\"Unused\":");
            AssertWritten(await SendZoneServerSave(Today(b[0]), header));
            AssertWritten(await SendZoneServerSave(Today(a[0]), header));
            Assert.Equal(10, await Stat(customerGUID, "Strength"));
        }

        private static readonly System.Text.Json.JsonSerializerOptions Web = new(System.Text.Json.JsonSerializerDefaults.Web);

        private static T Bind<T>(string body) => System.Text.Json.JsonSerializer.Deserialize<T>(body, Web);

        private Task<SuccessAndErrorMessage> SendZoneServerSave(string body, HeaderCustomerGUID header)
        {
            if (body.Contains("\"characterStats\""))
            {
                var stats = Bind<UpdateCharacterStatsRequest>(body);
                stats.SetData(Characters(), header);
                return stats.Handle();
            }
            if (body.Contains("\"characterQuests\""))
            {
                var quests = Bind<UpdateCharacterQuestsRequest>(body);
                quests.SetData(Characters(), header);
                return quests.Handle();
            }
            var abilities = Bind<UpdateCharacterAbilitiesRequest>(body);
            abilities.SetData(Characters(), header);
            return abilities.Handle();
        }

        private static Task AssertRequired(SuccessAndErrorMessage reply)
        {
            Assert.False(reply.Success);
            Assert.Equal("save_sequence_required", reply.ErrorMessage);
            return Task.CompletedTask;
        }

        [PostgresFact]
        public async Task TodaysClient_ReplacedOwnersLateSaveCannotUndoTheNewOwnersWrite()
        {
            (Guid customerGUID, Guid oldToken) = await SeedOwnedCharacter(sequencedSaves: false);
            await AssertSaved(Stats(customerGUID, oldToken, null, ("Strength", 5)));
            UpdateCharacterStatsRequest late = Stats(customerGUID, oldToken, null, ("Strength", 4), ("Agility", 9));

            Guid newToken = (await Owners().ClaimByName(customerGUID, CharName, OwningZone)).OwnerToken;
            await AssertSaved(Stats(customerGUID, newToken, null, ("Strength", 6)));
            await AssertSaved(late);

            Assert.Equal(6, await Stat(customerGUID, "Strength"));
            Assert.Equal(9, await Stat(customerGUID, "Agility"));
        }

        // Without an owner token (possible only while the character has no owner, as for legacy builds) nothing is
        // versioned: the last write wins, as before.
        [PostgresFact]
        public async Task OwnerlessSaves_StayLastWriteWins()
        {
            Guid customerGUID = await SeedCharacter();

            UpdateCharacterStatsRequest a = Stats(customerGUID, null, null, ("Strength", 10));
            await AssertSaved(Stats(customerGUID, null, null, ("Strength", 11)));
            await AssertSaved(a);

            Assert.Equal(10, await Stat(customerGUID, "Strength"));
        }

        [PostgresFact]
        public async Task OlderQuestSave_KeepsTheNewerJournal_AndWritesQuestsTheNewerOneDidNotCarry()
        {
            (Guid customerGUID, Guid token) = await SeedOwnedCharacter(sequencedSaves: true);

            await AssertSaved(Quests(customerGUID, token, 2, ("Quest.Main", "step2")));
            await AssertSaved(Quests(customerGUID, token, 1, ("Quest.Main", "step1"), ("Quest.Side", "side1")));

            Assert.Equal("step2", await Journal(customerGUID, "Quest.Main"));
            Assert.Equal("side1", await Journal(customerGUID, "Quest.Side"));
        }

        // Every entry of one save carries the same version, so the per-key check alone would keep a repeated quest's
        // first entry. The last one wins, as it did before saves were ordered, in standalone and combined saves alike.
        [PostgresTheory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task QuestListedTwiceInOneSave_KeepsItsLastEntry(bool sequencedSaves)
        {
            (Guid customerGUID, Guid token) = await SeedOwnedCharacter(sequencedSaves);
            long? sequence = sequencedSaves ? 1 : null;

            await AssertSaved(Quests(customerGUID, token, sequence, ("Quest.Main", "step1"), ("Quest.Side", "side1"), ("Quest.Main", "step2")));

            Assert.Equal("step2", await Journal(customerGUID, "Quest.Main"));
            Assert.Equal("side1", await Journal(customerGUID, "Quest.Side"));

            UpdateCharacterDataRequest combined = CharacterData(customerGUID, token, sequencedSaves ? 2 : null, ("Strength", 11), ("Quest.Main", "step3"));
            combined.CharQuests = new List<UpdateCharacterQuest>
            {
                new() { QuestIDTag = "Quest.Main", QuestJournalTagContainer = "step3", CustomData = "" },
                new() { QuestIDTag = "Quest.Main", QuestJournalTagContainer = "step4", CustomData = "" }
            };
            UpdateCharacterDataResponse result = await combined.Handle();
            Assert.True(result.Success, result.ErrorMessage);

            Assert.Equal("step4", await Journal(customerGUID, "Quest.Main"));
        }

        [PostgresFact]
        public async Task OlderAbilitySave_KeepsTheNewerLevel_AndWritesAbilitiesTheNewerOneDidNotCarry()
        {
            (Guid customerGUID, Guid token) = await SeedOwnedCharacter(sequencedSaves: true);

            await AssertSaved(Abilities(customerGUID, token, 2, ("Ability.Fireball", 5)));
            await AssertSaved(Abilities(customerGUID, token, 1, ("Ability.Fireball", 4), ("Ability.Frost", 1)));

            Assert.Equal(5, await AbilityLevel(customerGUID, "Ability.Fireball"));
            Assert.Equal(1, await AbilityLevel(customerGUID, "Ability.Frost"));
        }

        [PostgresFact]
        public async Task CombinedAndStandaloneSaves_ShareOneOrder()
        {
            (Guid customerGUID, Guid token) = await SeedOwnedCharacter(sequencedSaves: true);

            // The combined save is newest; standalone saves taken before it arrive afterwards.
            UpdateCharacterDataResponse combined = await CharacterData(customerGUID, token, 3, ("Strength", 11), ("Quest.Main", "step3")).Handle();
            Assert.True(combined.Success, combined.ErrorMessage);
            await AssertSaved(Stats(customerGUID, token, 2, ("Strength", 10)));
            await AssertSaved(Quests(customerGUID, token, 2, ("Quest.Main", "step2")));

            Assert.Equal(11, await Stat(customerGUID, "Strength"));
            Assert.Equal("step3", await Journal(customerGUID, "Quest.Main"));

            // A standalone save is newest; a combined one taken before it arrives afterwards.
            await AssertSaved(Stats(customerGUID, token, 5, ("Strength", 13)));
            combined = await CharacterData(customerGUID, token, 4, ("Strength", 12), ("Quest.Main", "step4")).Handle();
            Assert.True(combined.Success, combined.ErrorMessage);

            Assert.Equal(13, await Stat(customerGUID, "Strength"));
            Assert.Equal("step4", await Journal(customerGUID, "Quest.Main"));
        }

        // SaveSeq orders a sequenced token's bag (issue #227) and nothing else: its quests and stats are ordered per key by
        // SaveSequence. Combined saves with partial lists, delivered in reverse, therefore both land: the older one loses
        // the bag and the keys the newer one wrote, and still writes the quest and the stat only it carried.
        [PostgresFact]
        public async Task SequencedToken_ReversedCombinedSaves_LoseOnlyTheBagAndTheSharedKeys()
        {
            (Guid customerGUID, Guid token) = await SeedOwnedCharacter(sequencedSaves: true);

            UpdateCharacterDataRequest older = CharacterData(customerGUID, token, 1, ("Strength", 10), ("Quest.Side", "side1"), Bag("OlderBag"), saveSeq: 1);
            AddTo(older, ("Agility", 3), ("Quest.Main", "step1"));
            UpdateCharacterDataResponse newer = await CharacterData(customerGUID, token, 2, ("Strength", 11), ("Quest.Main", "step2"), Bag("NewerBag"), saveSeq: 2).Handle();
            Assert.True(newer.Success, newer.ErrorMessage);

            UpdateCharacterDataResponse late = await older.Handle();
            Assert.True(late.Success, late.ErrorMessage);
            Assert.Equal("superseded", late.ReasonCode);
            Assert.Equal(2, late.InventorySaveSeq);

            Assert.Equal(new[] { "NewerBag" }, await Items(customerGUID));
            Assert.Equal(11, await Stat(customerGUID, "Strength"));
            Assert.Equal("step2", await Journal(customerGUID, "Quest.Main"));
            Assert.Equal(3, await Stat(customerGUID, "Agility"));
            Assert.Equal("side1", await Journal(customerGUID, "Quest.Side"));
            Assert.Equal(2, await StoredProgressSaveSeq(customerGUID));

            // A standalone save numbered after the next combined one keeps the key it wrote.
            await AssertSaved(Stats(customerGUID, token, 4, ("Strength", 13)));
            UpdateCharacterDataResponse newest = await CharacterData(customerGUID, token, 3, ("Strength", 12), ("Quest.Side", "side3"), Bag("NewestBag"), saveSeq: 3).Handle();
            Assert.True(newest.Success, newest.ErrorMessage);
            Assert.Equal("", newest.ReasonCode);
            Assert.Equal(new[] { "NewestBag" }, await Items(customerGUID));
            Assert.Equal(13, await Stat(customerGUID, "Strength"));
            Assert.Equal("side3", await Journal(customerGUID, "Quest.Side"));
            Assert.Equal(3, await StoredProgressSaveSeq(customerGUID));
        }

        // The same for a token ordered by receipt, whose combined saves are numbered by SaveSeq. Quests and stats are only ever
        // added or replaced, so the older save's other keys end up as they would have in order.
        [PostgresFact]
        public async Task TodaysClient_ReversedCombinedSaves_LoseOnlyTheBagAndTheSharedKeys()
        {
            (Guid customerGUID, Guid token) = await SeedOwnedCharacter(sequencedSaves: false);

            // Agility and Quest.Side already have a row from an earlier combined save; Vitality and Quest.New have none.
            UpdateCharacterDataRequest first = CharacterData(customerGUID, token, null, ("Agility", 1), ("Quest.Side", "side0"), Bag("FirstBag"), saveSeq: 1);
            Assert.True((await first.Handle()).Success);
            Assert.True((await CharacterData(customerGUID, token, null, ("Strength", 11), ("Quest.Main", "step2"), Bag("NewerBag"), saveSeq: 3).Handle()).Success);

            UpdateCharacterDataRequest Older()
            {
                UpdateCharacterDataRequest older = CharacterData(customerGUID, token, null, ("Agility", 3), ("Quest.Side", "side1"), Bag("OlderBag"), saveSeq: 2);
                AddTo(older, ("Strength", 10), ("Quest.Main", "step1"));
                AddTo(older, ("Vitality", 5), ("Quest.New", "new1"));
                return older;
            }

            // Sent twice: a retry changes nothing.
            for (int attempt = 0; attempt < 2; attempt++)
            {
                UpdateCharacterDataResponse late = await Older().Handle();
                Assert.True(late.Success, late.ErrorMessage);
                Assert.Equal("superseded", late.ReasonCode);

                Assert.Equal(new[] { "NewerBag" }, await Items(customerGUID));
                Assert.Equal(11, await Stat(customerGUID, "Strength"));
                Assert.Equal("step2", await Journal(customerGUID, "Quest.Main"));
                Assert.Equal(3, await Stat(customerGUID, "Agility"));
                Assert.Equal("side1", await Journal(customerGUID, "Quest.Side"));
                Assert.Equal(5, await Stat(customerGUID, "Vitality"));
                Assert.Equal("new1", await Journal(customerGUID, "Quest.New"));
                Assert.Equal(3, await StoredProgressSaveSeq(customerGUID));
            }
        }

        // An older combined save is known to be out of order, so when it was received says nothing: it replaces only what
        // SaveSeq proves older. A value a standalone save wrote, and a row from before saves were ordered (no version),
        // which may be the newer combined save's, stay as they are.
        [PostgresFact]
        public async Task TodaysClient_OlderCombinedSave_ReplacesNothingItIsNotKnownToBeNewerThan()
        {
            (Guid customerGUID, Guid token) = await SeedOwnedCharacter(sequencedSaves: false);
            await AssertSaved(Stats(customerGUID, token, null, ("Agility", 4)));
            await AssertSaved(Quests(customerGUID, token, null, ("Quest.Side", "side2")));
            await SeedUnversionedRows(customerGUID, ("Vitality", 6), ("Quest.Old", "old2"));
            Assert.True((await CharacterData(customerGUID, token, null, ("Strength", 11), ("Quest.Main", "step2"), Bag("NewerBag"), saveSeq: 9).Handle()).Success);

            // Received before the older combined save, and written after it.
            UpdateCharacterStatsRequest pending = Stats(customerGUID, token, null, ("Luck", 8));

            for (int attempt = 0; attempt < 2; attempt++)
            {
                UpdateCharacterDataRequest older = CharacterData(customerGUID, token, null, ("Agility", 3), ("Quest.Side", "side1"), Bag("OlderBag"), saveSeq: 8);
                AddTo(older, ("Vitality", 5), ("Quest.Old", "old1"));
                AddTo(older, ("Luck", 7), ("Quest.New", "new1"));
                Assert.Equal("superseded", (await older.Handle()).ReasonCode);

                Assert.Equal(4, await Stat(customerGUID, "Agility"));
                Assert.Equal("side2", await Journal(customerGUID, "Quest.Side"));
                Assert.Equal(6, await Stat(customerGUID, "Vitality"));
                Assert.Equal("old2", await Journal(customerGUID, "Quest.Old"));
                Assert.Equal(7, await Stat(customerGUID, "Luck"));
                Assert.Equal("new1", await Journal(customerGUID, "Quest.New"));
            }

            await AssertSaved(pending);
            Assert.Equal(8, await Stat(customerGUID, "Luck"));

            // The next combined save in order writes them all.
            UpdateCharacterDataRequest next = CharacterData(customerGUID, token, null, ("Agility", 5), ("Quest.Side", "side3"), Bag("NextBag"), saveSeq: 10);
            AddTo(next, ("Vitality", 7), ("Quest.Old", "old3"));
            Assert.Equal("", (await next.Handle()).ReasonCode);
            Assert.Equal(5, await Stat(customerGUID, "Agility"));
            Assert.Equal("side3", await Journal(customerGUID, "Quest.Side"));
            Assert.Equal(7, await Stat(customerGUID, "Vitality"));
            Assert.Equal("old3", await Journal(customerGUID, "Quest.Old"));
        }

        // Today's token is ordered by receipt, but its combined saves carry a SaveSeq, and ProgressSaveSeq lets the higher
        // one write. Delivered out of order (B, SaveSeq 2, received before A, SaveSeq 1) with A written first, receipt order
        // alone would then drop B's quests and stats for good. A standalone save in between is still ordered by receipt.
        [PostgresFact]
        public async Task TodaysClient_CombinedSavesAreOrderedAmongThemselvesBySaveSeqNotReceipt()
        {
            (Guid customerGUID, Guid token) = await SeedOwnedCharacter(sequencedSaves: false);

            UpdateCharacterDataRequest b = CharacterData(customerGUID, token, null, ("Strength", 11), ("Quest.Main", "step2"), Bag("NewerBag"), saveSeq: 2);
            UpdateCharacterDataRequest a = CharacterData(customerGUID, token, null, ("Strength", 10), ("Quest.Main", "step1"), Bag("OlderBag"), saveSeq: 1);
            Assert.True((await a.Handle()).Success);
            UpdateCharacterDataResponse newer = await b.Handle();

            Assert.True(newer.Success, newer.ErrorMessage);
            Assert.Equal("", newer.ReasonCode);
            Assert.Equal(new[] { "NewerBag" }, await Items(customerGUID));
            Assert.Equal(11, await Stat(customerGUID, "Strength"));
            Assert.Equal("step2", await Journal(customerGUID, "Quest.Main"));

            UpdateCharacterDataRequest next = CharacterData(customerGUID, token, null, ("Strength", 12), ("Quest.Main", "step3"), Bag("NextBag"), saveSeq: 3);
            await AssertSaved(Stats(customerGUID, token, null, ("Strength", 13)));
            Assert.True((await next.Handle()).Success);
            Assert.Equal(13, await Stat(customerGUID, "Strength"));
            Assert.Equal("step3", await Journal(customerGUID, "Quest.Main"));
        }

        // InventorySaveSeqTests has this for a character nobody owns. With a token the rows carry a version too, and the
        // resend after a refused bag must still write its bag, quests and stats. It keeps its SaveSeq; a sequenced token
        // gives the changed quests and stats a new SaveSequence. The original body sent once more then changes nothing on a
        // sequenced token, however late it is received; by receipt, only the original's own late delivery can be told.
        [PostgresTheory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task CombinedSaveSentAgainAfterARefusedBag_WritesAllThreeSections(bool sequencedSaves)
        {
            (Guid customerGUID, Guid token) = await SeedOwnedCharacter(sequencedSaves);
            long revision = await Revision(customerGUID);
            long? sequence = sequencedSaves ? 1 : null;

            UpdateCharacterDataRequest first = CharacterData(customerGUID, token, sequence, ("Strength", 10), ("Quest.Main", "step1"), Bag("NewBag"), saveSeq: 9);
            first.ExpectedRevision = revision + 1;
            Assert.Equal("stale_revision", (await first.Handle()).ReasonCode);
            Assert.Equal(10, await Stat(customerGUID, "Strength"));

            UpdateCharacterDataRequest again = CharacterData(customerGUID, token, sequence + 1, ("Strength", 11), ("Quest.Main", "step2"), Bag("NewBag"), saveSeq: 9);
            again.ExpectedRevision = revision;
            UpdateCharacterDataResponse resent = await again.Handle();

            Assert.True(resent.Success, resent.ErrorMessage);
            await AssertResentStored();

            await first.Handle();
            await AssertResentStored();

            if (sequencedSaves)
            {
                UpdateCharacterDataRequest original = CharacterData(customerGUID, token, 1, ("Strength", 10), ("Quest.Main", "step1"), Bag("NewBag"), saveSeq: 9);
                Assert.Equal("superseded", (await original.Handle()).ReasonCode);
                await AssertResentStored();

                // The same number with other values is not a newer snapshot.
                await AssertSaved(Stats(customerGUID, token, 2, ("Strength", 1)));
                await AssertSaved(Quests(customerGUID, token, 2, ("Quest.Main", "other")));
                await AssertResentStored();
            }

            async Task AssertResentStored()
            {
                Assert.Equal(new[] { "NewBag" }, await Items(customerGUID));
                Assert.Equal(11, await Stat(customerGUID, "Strength"));
                Assert.Equal("step2", await Journal(customerGUID, "Quest.Main"));
            }
        }

        // The save_sequence_required refusal comes before the bag is looked at, so it neither writes the bag nor stores
        // its SaveSeq: resent with its SaveSequence, the same save is written in full.
        [PostgresFact]
        public async Task CombinedSaveRefusedForAMissingSaveSequence_WritesNoBagAndStoresNoSaveSeq()
        {
            (Guid customerGUID, Guid token) = await SeedOwnedCharacter(sequencedSaves: true);
            await AssertSaved(Stats(customerGUID, token, 1, ("Strength", 10)));

            UpdateCharacterDataResponse refused = await CharacterData(customerGUID, token, null, ("Strength", 1), ("Quest.Main", "step1"), Bag("NewBag"), saveSeq: 5).Handle();
            Assert.False(refused.Success);
            Assert.Equal("save_sequence_required", refused.ReasonCode);
            Assert.Empty(await Items(customerGUID));
            Assert.Equal(0, await StoredSaveSeq(customerGUID));
            Assert.Equal(0, await StoredProgressSaveSeq(customerGUID));

            UpdateCharacterDataResponse resent = await CharacterData(customerGUID, token, 2, ("Strength", 1), ("Quest.Main", "step1"), Bag("NewBag"), saveSeq: 5).Handle();
            Assert.True(resent.Success, resent.ErrorMessage);
            Assert.Equal("", resent.ReasonCode);
            Assert.Equal(new[] { "NewBag" }, await Items(customerGUID));
            Assert.Equal(5, await StoredSaveSeq(customerGUID));
            Assert.Equal(1, await Stat(customerGUID, "Strength"));
            Assert.Equal("step1", await Journal(customerGUID, "Quest.Main"));
        }

        [PostgresFact]
        public async Task Handover_NewOwnerStartsItsOwnCount_AndTheReplacedOwnersLateSaveCannotUndoIt()
        {
            (Guid customerGUID, Guid oldToken) = await SeedOwnedCharacter(sequencedSaves: true);
            await AssertSaved(Stats(customerGUID, oldToken, 100, ("Strength", 5)));

            ClaimCharacterResult claim = await Owners().ClaimByName(customerGUID, CharName, OwningZone, sequencedSaves: true);
            Assert.True(claim.Success);
            Assert.True(claim.HandoverSeconds > 0);
            Guid newToken = claim.OwnerToken;

            // The new owner (a new zone server, or the same one restarted) counts from 1 again.
            await AssertSaved(Stats(customerGUID, newToken, 1, ("Strength", 6)));
            Assert.Equal(6, await Stat(customerGUID, "Strength"));

            // The replaced owner's last save still lands during the handover, but only on keys the new owner has not written.
            await AssertSaved(Stats(customerGUID, oldToken, 101, ("Strength", 4), ("Agility", 9)));
            Assert.Equal(6, await Stat(customerGUID, "Strength"));
            Assert.Equal(9, await Stat(customerGUID, "Agility"));

            // The new owner overwrites what the replaced owner wrote, whatever the numbers.
            await AssertSaved(Stats(customerGUID, newToken, 2, ("Agility", 7)));
            Assert.Equal(7, await Stat(customerGUID, "Agility"));
        }

        [PostgresFact]
        public async Task StaleOwnerAndStaleZone_AreStillRefusedWhateverTheSequence()
        {
            (Guid customerGUID, Guid oldToken) = await SeedOwnedCharacter(sequencedSaves: true);
            await AssertSaved(Stats(customerGUID, oldToken, 1, ("Strength", 5)));

            Guid newToken = (await Owners().ClaimByName(customerGUID, CharName, OwningZone, sequencedSaves: true)).OwnerToken;
            await EndHandover(customerGUID);
            Assert.IsType<StaleOwnerResult>(await Stats(customerGUID, oldToken, 1000, ("Strength", 1)).Handle());

            UpdateCharacterStatsRequest otherZone = Stats(customerGUID, newToken, 1, ("Strength", 2));
            otherZone.ZoneInstanceID = OwningZone + 1;
            Assert.Equal("stale_zone", (await otherZone.Handle()).ErrorMessage);

            Assert.Equal(5, await Stat(customerGUID, "Strength"));
        }

        // A dialogue reward claim writes quest rows too, so it is ordered with the token's other quest saves: a quest save
        // received before the claim but written after it cannot take the claim's journal entry back.
        [PostgresFact]
        public async Task TodaysClient_QuestSaveReceivedBeforeARewardClaimButWrittenAfter_KeepsTheClaimsJournal()
        {
            (Guid customerGUID, Guid token) = await SeedOwnedCharacter(sequencedSaves: false);

            UpdateCharacterQuestsRequest older = Quests(customerGUID, token, null, ("Quest.Main", "step1"), ("Quest.Side", "side1"));
            UpdateCharacterDataResponse claim = await RewardClaim(customerGUID, token, null, ("Quest.Main", "WeaponChosen"), "Bow", await Revision(customerGUID)).Handle();
            Assert.True(claim.Success, claim.ReasonCode);
            await AssertSaved(older);

            Assert.Equal("WeaponChosen", await Journal(customerGUID, "Quest.Main"));
            Assert.Equal("side1", await Journal(customerGUID, "Quest.Side"));
            Assert.Equal(new[] { "Bow" }, await Items(customerGUID));
        }

        [PostgresFact]
        public async Task SequencedToken_RewardClaimIsOrderedBySaveSequence_AndRefusedWholeWithoutOne()
        {
            (Guid customerGUID, Guid token) = await SeedOwnedCharacter(sequencedSaves: true);
            await AssertSaved(Quests(customerGUID, token, 1, ("Quest.Main", "step1")));
            long revision = await Revision(customerGUID);

            UpdateCharacterDataResponse refused = await RewardClaim(customerGUID, token, null, ("Quest.Main", "WeaponChosen"), "Bow", revision).Handle();
            Assert.False(refused.Success);
            Assert.Equal("save_sequence_required", refused.ReasonCode);
            Assert.Empty(await Items(customerGUID));
            Assert.Equal("step1", await Journal(customerGUID, "Quest.Main"));
            Assert.Equal(revision, await Revision(customerGUID));

            UpdateCharacterDataResponse claim = await RewardClaim(customerGUID, token, 3, ("Quest.Main", "WeaponChosen"), "Bow", revision).Handle();
            Assert.True(claim.Success, claim.ReasonCode);
            // A quest save numbered before the claim arrives late and changes nothing; a later one still lands.
            await AssertSaved(Quests(customerGUID, token, 2, ("Quest.Main", "step2")));
            Assert.Equal("WeaponChosen", await Journal(customerGUID, "Quest.Main"));
            await AssertSaved(Quests(customerGUID, token, 4, ("Quest.Main", "step3")));
            Assert.Equal("step3", await Journal(customerGUID, "Quest.Main"));
            Assert.Equal(new[] { "Bow" }, await Items(customerGUID));
        }

        // The reverse: a newer quest save already wrote one of the claim's quest rows (it does not touch EconomyRevision,
        // so the claim's revision still matches). The claim cannot store its journal entry, so it is refused whole: no
        // bag or SaveSeq, no claim field and no revision bump, so the zone server is told nothing was paid. If that reply
        // is lost the zone server sends the same body again. The retry is received after the quest save, so on a token
        // ordered by receipt only the recorded refusal keeps it from paying and putting the claim's older journal back.
        [PostgresTheory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task RewardClaimOlderThanAQuestSaveAlreadyWritten_IsRefusedAndWritesNothing(bool sequencedSaves)
        {
            (Guid customerGUID, Guid token) = await SeedOwnedCharacter(sequencedSaves);
            long revision = await Revision(customerGUID);

            // Built (numbered, received) first, written last.
            CommitRewardClaimRequest claim = RewardClaim(customerGUID, token, sequencedSaves ? 3 : null, ("Quest.Main", "WeaponChosen"), "Bow", revision, saveSeq: 7);
            await AssertSaved(Quests(customerGUID, token, sequencedSaves ? 4 : null, ("Quest.Main", "step2")));

            UpdateCharacterDataResponse refused = await claim.Handle();
            await AssertRefused(refused);

            CommitRewardClaimRequest retry = RewardClaim(customerGUID, token, sequencedSaves ? 3 : null, ("Quest.Main", "WeaponChosen"), "Bow", revision, saveSeq: 7);
            retry.OperationId = claim.OperationId;
            await AssertRefused(await retry.Handle());

            // A new claim (a new OperationId) built after the quest save is not held back by the refused one.
            UpdateCharacterDataResponse next = await RewardClaim(customerGUID, token, sequencedSaves ? 5 : null, ("Quest.Main", "step2,WeaponChosen"), "Bow", revision, saveSeq: 8).Handle();
            Assert.True(next.Success, next.ReasonCode);
            Assert.Equal("step2,WeaponChosen", await Journal(customerGUID, "Quest.Main"));
            Assert.Equal(new[] { "Bow" }, await Items(customerGUID));
            Assert.Equal(8, await StoredSaveSeq(customerGUID));

            async Task AssertRefused(UpdateCharacterDataResponse reply)
            {
                Assert.False(reply.Success);
                Assert.Equal("quest_superseded", reply.ReasonCode);
                Assert.Equal("step2", await Journal(customerGUID, "Quest.Main"));
                Assert.Empty(await Items(customerGUID));
                Assert.Null(await ClaimField(customerGUID));
                Assert.Equal(revision, await Revision(customerGUID));
                Assert.Equal(0, await StoredSaveSeq(customerGUID));
                Assert.Equal("refused", await OperationState(claim.OperationId));
            }
        }

        // A claim and a combined save share the SaveSeq counter. An older combined save written first must not get the
        // claim refused, and one written after it must not take the claim's journal entry back, whatever order this
        // service received them in.
        [PostgresFact]
        public async Task TodaysClient_RewardClaimAndCombinedSavesAreOrderedBySaveSeq()
        {
            (Guid customerGUID, Guid token) = await SeedOwnedCharacter(sequencedSaves: false);

            UpdateCharacterDataRequest earlier = CharacterData(customerGUID, token, null, ("Strength", 10), ("Quest.Main", "step1"), Bag("OldBag"), saveSeq: 5);
            CommitRewardClaimRequest claim = RewardClaim(customerGUID, token, null, ("Quest.Main", "WeaponChosen"), "Bow", await Revision(customerGUID), saveSeq: 7);
            UpdateCharacterDataRequest later = CharacterData(customerGUID, token, null, ("Strength", 11), ("Quest.Main", "step1"), Bag("OldBag"), saveSeq: 6);
            Assert.True((await later.Handle()).Success);
            claim.ExpectedRevision = await Revision(customerGUID);

            UpdateCharacterDataResponse paid = await claim.Handle();
            Assert.True(paid.Success, paid.ReasonCode);
            Assert.Equal("superseded", (await earlier.Handle()).ReasonCode);

            Assert.Equal("WeaponChosen", await Journal(customerGUID, "Quest.Main"));
            Assert.Equal(new[] { "Bow" }, await Items(customerGUID));

            // The same from the other side: the claim first, then an older combined save received after it.
            (customerGUID, token) = await SeedOwnedCharacter(sequencedSaves: false);
            paid = await RewardClaim(customerGUID, token, null, ("Quest.Main", "WeaponChosen"), "Bow", await Revision(customerGUID), saveSeq: 7).Handle();
            Assert.True(paid.Success, paid.ReasonCode);
            UpdateCharacterDataResponse late = await CharacterData(customerGUID, token, null, ("Strength", 11), ("Quest.Main", "step1"), Bag("OldBag"), saveSeq: 6).Handle();

            Assert.Equal("superseded", late.ReasonCode);
            Assert.Equal("WeaponChosen", await Journal(customerGUID, "Quest.Main"));
            Assert.Equal(11, await Stat(customerGUID, "Strength"));
            Assert.Equal(new[] { "Bow" }, await Items(customerGUID));
        }

        // A standalone quest save has no number on a receipt-ordered token, but it must not make the row forget the claim's:
        // the combined save taken before the claim is still older than both, however late it is received.
        [PostgresFact]
        public async Task TodaysClient_StandaloneSaveAfterARewardClaim_StillKeepsAnOlderCombinedSaveOut()
        {
            (Guid customerGUID, Guid token) = await SeedOwnedCharacter(sequencedSaves: false);
            UpdateCharacterDataResponse paid = await RewardClaim(customerGUID, token, null, ("Quest.Main", "WeaponChosen"), "Bow", await Revision(customerGUID), saveSeq: 7).Handle();
            Assert.True(paid.Success, paid.ReasonCode);
            await AssertSaved(Quests(customerGUID, token, null, ("Quest.Main", "WeaponChosen,step2")));
            await AssertSaved(Quests(customerGUID, token, null, ("Quest.Main", "WeaponChosen,step3")));

            UpdateCharacterDataResponse late = await CharacterData(customerGUID, token, null, ("Strength", 11), ("Quest.Main", "step1"), Bag("OldBag"), saveSeq: 6).Handle();

            Assert.Equal("superseded", late.ReasonCode);
            Assert.Equal("WeaponChosen,step3", await Journal(customerGUID, "Quest.Main"));
            Assert.Equal(new[] { "Bow" }, await Items(customerGUID));
            Assert.Equal(11, await Stat(customerGUID, "Strength"));

            // A combined save taken after the claim and received after the standalone save is the newest.
            Assert.True((await CharacterData(customerGUID, token, null, ("Strength", 12), ("Quest.Main", "WeaponChosen,step4"), Bag("Bow"), saveSeq: 8).Handle()).Success);
            Assert.Equal("WeaponChosen,step4", await Journal(customerGUID, "Quest.Main"));
        }

        // A combined save sent again with its SaveSeq was taken before a standalone save that landed in between.
        [PostgresFact]
        public async Task TodaysClient_CombinedSaveSentAgainAfterAStandaloneSave_KeepsTheStandaloneValue()
        {
            (Guid customerGUID, Guid token) = await SeedOwnedCharacter(sequencedSaves: false);
            UpdateCharacterDataRequest Combined() => CharacterData(customerGUID, token, null, ("Strength", 10), ("Quest.Main", "step1"), Bag("NewBag"), saveSeq: 9);

            Assert.True((await Combined().Handle()).Success);
            await AssertSaved(Stats(customerGUID, token, null, ("Strength", 11)));
            Assert.True((await Combined().Handle()).Success);

            Assert.Equal(11, await Stat(customerGUID, "Strength"));
        }

        // The other commit order: the standalone save is received after the combined one and commits before its first attempt.
        // That attempt loses the keys both carry but stores its SaveSeq, so its retry, received last, must still lose them.
        [PostgresFact]
        public async Task TodaysClient_CombinedSaveThatLostToAStandaloneSave_StillLosesWhenSentAgain()
        {
            (Guid customerGUID, Guid token) = await SeedOwnedCharacter(sequencedSaves: false);
            UpdateCharacterDataRequest Combined()
            {
                UpdateCharacterDataRequest combined = CharacterData(customerGUID, token, null, ("Strength", 10), ("Quest.Main", "step1"), Bag("NewBag"), saveSeq: 9);
                AddTo(combined, ("Agility", 3), ("Quest.Side", "side1"));
                return combined;
            }

            UpdateCharacterDataRequest first = Combined();
            await AssertSaved(Stats(customerGUID, token, null, ("Strength", 11)));
            await AssertSaved(Quests(customerGUID, token, null, ("Quest.Main", "step2")));

            foreach (UpdateCharacterDataRequest attempt in new[] { first, Combined(), Combined() })
            {
                Assert.True((await attempt.Handle()).Success);
                Assert.Equal(9, await StoredProgressSaveSeq(customerGUID));
                Assert.Equal(11, await Stat(customerGUID, "Strength"));
                Assert.Equal("step2", await Journal(customerGUID, "Quest.Main"));
                Assert.Equal(3, await Stat(customerGUID, "Agility"));
                Assert.Equal("side1", await Journal(customerGUID, "Quest.Side"));
            }

            // Later saves of either kind still write them.
            await AssertSaved(Stats(customerGUID, token, null, ("Strength", 12)));
            Assert.Equal(12, await Stat(customerGUID, "Strength"));
            Assert.True((await CharacterData(customerGUID, token, null, ("Strength", 13), ("Quest.Main", "step3"), Bag("NextBag"), saveSeq: 10).Handle()).Success);
            Assert.Equal(13, await Stat(customerGUID, "Strength"));
            Assert.Equal("step3", await Journal(customerGUID, "Quest.Main"));
        }

        // A combined save whose bag was refused is sent again with its SaveSeq, and a reward claim with a higher SaveSeq
        // landed in between. A sequenced token rebuilds the resend's quests and stats after the claim, with a new
        // SaveSequence: the rebuilt quest is the newest, so the claim's higher bag SaveSeq must not hold it back, while a
        // claim snapshot older than it is still refused. A receipt-ordered token's resend has no newer number for its
        // quests, so the claim's journal stays (issue #388).
        [PostgresTheory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task CombinedSaveRebuiltAfterARewardClaim_IsOrderedBySaveSequenceOnlyWhenSequenced(bool sequencedSaves)
        {
            (Guid customerGUID, Guid token) = await SeedOwnedCharacter(sequencedSaves);
            long revision = await Revision(customerGUID);

            UpdateCharacterDataRequest first = CharacterData(customerGUID, token, sequencedSaves ? 1 : null, ("Strength", 10), ("Quest.Main", "step1"), Bag("OldBag"), saveSeq: 5);
            first.ExpectedRevision = revision + 1;
            Assert.Equal("stale_revision", (await first.Handle()).ReasonCode);
            Assert.Equal("step1", await Journal(customerGUID, "Quest.Main"));

            UpdateCharacterDataResponse paid = await RewardClaim(customerGUID, token, sequencedSaves ? 2 : null, ("Quest.Main", "step1,WeaponChosen"), "Bow", revision, saveSeq: 6).Handle();
            Assert.True(paid.Success, paid.ReasonCode);
            Assert.Equal("step1,WeaponChosen", await Journal(customerGUID, "Quest.Main"));

            UpdateCharacterDataRequest rebuilt = CharacterData(customerGUID, token, sequencedSaves ? 3 : null, ("Strength", 11), ("Quest.Main", "step1,WeaponChosen,step2"), Bag("Bow"), saveSeq: 5);
            rebuilt.ExpectedRevision = await Revision(customerGUID);
            UpdateCharacterDataResponse resent = await rebuilt.Handle();

            Assert.True(resent.Success, resent.ErrorMessage);
            Assert.Equal("superseded", resent.ReasonCode);
            Assert.Equal(new[] { "Bow" }, await Items(customerGUID));
            Assert.Equal(11, await Stat(customerGUID, "Strength"));

            if (!sequencedSaves)
            {
                Assert.Equal("step1,WeaponChosen", await Journal(customerGUID, "Quest.Main"));
                return;
            }

            Assert.Equal("step1,WeaponChosen,step2", await Journal(customerGUID, "Quest.Main"));

            // A claim snapshot taken before the rebuilt save, delivered after it with a bag SaveSeq that passes, is
            // refused whole and does not put its journal back.
            long paidRevision = await Revision(customerGUID);
            UpdateCharacterDataResponse stale = await RewardClaim(customerGUID, token, 2, ("Quest.Main", "step1,WeaponChosen,Shield"), "Shield", paidRevision, saveSeq: 7).Handle();
            Assert.False(stale.Success);
            Assert.Equal("quest_superseded", stale.ReasonCode);
            Assert.Equal("step1,WeaponChosen,step2", await Journal(customerGUID, "Quest.Main"));
            Assert.Equal(new[] { "Bow" }, await Items(customerGUID));
            Assert.Equal(paidRevision, await Revision(customerGUID));
        }

        // The claim side of the same rule. A combined save whose bag was refused stored its quests and its ProgressSaveSeq.
        // A receipt-ordered token's claim with a lower SaveSeq is refused whole ("superseded", issue #388). A sequenced
        // token's claim is ordered per quest row by SaveSequence: one that carries none of the newer save's quests pays
        // and writes its own quest, and one that carries an older snapshot of them is refused whole.
        [PostgresTheory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task RewardClaimWithALowerSaveSeqThanAStoredCombinedSave_IsOrderedBySaveSequenceOnlyWhenSequenced(bool sequencedSaves)
        {
            (Guid customerGUID, Guid token) = await SeedOwnedCharacter(sequencedSaves);
            long revision = await Revision(customerGUID);

            UpdateCharacterDataRequest combined = CharacterData(customerGUID, token, sequencedSaves ? 3 : null, ("Strength", 10), ("Quest.Side", "side2"), Bag("OldBag"), saveSeq: 8);
            combined.ExpectedRevision = revision + 1;
            Assert.Equal("stale_revision", (await combined.Handle()).ReasonCode);
            Assert.Equal(8, await StoredProgressSaveSeq(customerGUID));

            UpdateCharacterDataResponse olderSnapshot = await RewardClaim(customerGUID, token, sequencedSaves ? 2 : null, ("Quest.Side", "side1,WeaponChosen"), "Bow", revision, saveSeq: 7).Handle();
            Assert.False(olderSnapshot.Success);
            Assert.Equal(sequencedSaves ? "quest_superseded" : "superseded", olderSnapshot.ReasonCode);
            Assert.Equal("side2", await Journal(customerGUID, "Quest.Side"));
            Assert.Empty(await Items(customerGUID));

            UpdateCharacterDataResponse otherQuest = await RewardClaim(customerGUID, token, sequencedSaves ? 4 : null, ("Quest.Main", "WeaponChosen"), "Bow", revision, saveSeq: 7).Handle();
            if (sequencedSaves)
            {
                Assert.True(otherQuest.Success, otherQuest.ReasonCode);
                Assert.Equal("WeaponChosen", await Journal(customerGUID, "Quest.Main"));
                Assert.Equal(new[] { "Bow" }, await Items(customerGUID));
            }
            else
            {
                Assert.Equal("superseded", otherQuest.ReasonCode);
                Assert.Null(await Journal(customerGUID, "Quest.Main"));
                Assert.Empty(await Items(customerGUID));
            }
            Assert.Equal("side2", await Journal(customerGUID, "Quest.Side"));
        }

        private static void AddTo(UpdateCharacterDataRequest request, (string Stat, int Value) stat, (string Quest, string Journal) quest)
        {
            request.CharStats = request.CharStats.Append(new UpdateCharacterStats { StatIdentifier = stat.Stat, Value = stat.Value }).ToList();
            request.CharQuests = request.CharQuests.Append(new UpdateCharacterQuest { QuestIDTag = quest.Quest, QuestJournalTagContainer = quest.Journal, CustomData = "" }).ToList();
        }

        private static async Task AssertSaved(UpdateCharacterStatsRequest request) => AssertWritten(await request.Handle());
        private static async Task AssertSaved(UpdateCharacterQuestsRequest request) => AssertWritten(await request.Handle());
        private static async Task AssertSaved(UpdateCharacterAbilitiesRequest request) => AssertWritten(await request.Handle());

        // A save that loses to a newer one on every key still succeeds: there is nothing for the caller to retry.
        private static void AssertWritten(SuccessAndErrorMessage result)
        {
            Assert.IsNotType<StaleOwnerResult>(result);
            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal("", result.ErrorMessage ?? "");
        }

        // Each request is stamped as received when it is built, as model binding builds it.
        private UpdateCharacterStatsRequest Stats(Guid customerGUID, Guid? token, long? sequence, params (string Stat, int Value)[] stats)
        {
            var request = new UpdateCharacterStatsRequest
            {
                CharacterName = CharName,
                OwnerToken = token,
                ZoneInstanceID = OwningZone,
                SaveSequence = sequence,
                CharacterStats = stats.Select(s => new UpdateCharacterStats { StatIdentifier = s.Stat, Value = s.Value }).ToList()
            };
            request.SetData(Characters(), new HeaderCustomerGUID { CustomerGUID = customerGUID });
            return request;
        }

        private UpdateCharacterQuestsRequest Quests(Guid customerGUID, Guid token, long? sequence, params (string Quest, string Journal)[] quests)
        {
            var request = new UpdateCharacterQuestsRequest
            {
                CharacterName = CharName,
                OwnerToken = token,
                ZoneInstanceID = OwningZone,
                SaveSequence = sequence,
                CharacterQuests = quests.Select(q => new UpdateCharacterQuest { QuestIDTag = q.Quest, QuestJournalTagContainer = q.Journal, CustomData = "" }).ToList()
            };
            request.SetData(Characters(), new HeaderCustomerGUID { CustomerGUID = customerGUID });
            return request;
        }

        private UpdateCharacterAbilitiesRequest Abilities(Guid customerGUID, Guid token, long? sequence, params (string Ability, int Level)[] abilities)
        {
            var request = new UpdateCharacterAbilitiesRequest
            {
                CharacterName = CharName,
                OwnerToken = token,
                SaveSequence = sequence,
                CharacterAbilities = abilities.Select(a => new CharacterAbilityDto { AbilityIdTag = a.Ability, CurrentAbilityLevel = a.Level, ActualAbilityLevel = a.Level }).ToList()
            };
            request.SetData(Characters(), new HeaderCustomerGUID { CustomerGUID = customerGUID });
            return request;
        }

        // An empty bag and no bag SaveSeq unless given.
        private UpdateCharacterDataRequest CharacterData(Guid customerGUID, Guid token, long? sequence, (string Stat, int Value) stat, (string Quest, string Journal) quest,
            List<UpdateCharacterInventory> bag = null, long? saveSeq = null)
        {
            var request = new UpdateCharacterDataRequest
            {
                CharacterName = CharName,
                OwnerToken = token,
                ZoneInstanceID = OwningZone,
                SaveSequence = sequence,
                SaveSeq = saveSeq,
                CharQuests = new List<UpdateCharacterQuest> { new() { QuestIDTag = quest.Quest, QuestJournalTagContainer = quest.Journal, CustomData = "" } },
                CharInventory = bag ?? new List<UpdateCharacterInventory>(),
                CharStats = new List<UpdateCharacterStats> { new() { StatIdentifier = stat.Stat, Value = stat.Value } }
            };
            request.SetData(Characters(), new HeaderCustomerGUID { CustomerGUID = customerGUID }, new EconomyOptions());
            return request;
        }

        private CommitRewardClaimRequest RewardClaim(Guid customerGUID, Guid token, long? sequence, (string Quest, string Journal) quest, string item,
            long expectedRevision, long? saveSeq = null)
        {
            var request = new CommitRewardClaimRequest
            {
                CharacterName = CharName,
                OwnerToken = token,
                OperationId = Guid.NewGuid(),
                ExpectedRevision = expectedRevision,
                SaveSeq = saveSeq,
                SaveSequence = sequence,
                Inventory = Bag(item),
                CharacterQuests = new List<UpdateCharacterQuest> { new() { QuestIDTag = quest.Quest, QuestJournalTagContainer = quest.Journal, CustomData = "" } },
                CustomFieldName = "CharacterPersistentData",
                FieldValue = $"{{\"claims\":[\"{item}\"]}}"
            };
            request.SetData(Characters(), new HeaderCustomerGUID { CustomerGUID = customerGUID });
            return request;
        }

        private async Task<string> ClaimField(Guid customerGUID)
        {
            await using var connection = new NpgsqlConnection(_databases.ConnectionString(Source));
            return await connection.QuerySingleOrDefaultAsync<string>(
                "SELECT FieldValue FROM CustomCharacterData WHERE CustomerGUID = @CustomerGUID AND CustomFieldName = 'CharacterPersistentData'",
                new { CustomerGUID = customerGUID });
        }

        private async Task<string> OperationState(Guid operationId)
        {
            await using var connection = new NpgsqlConnection(_databases.ConnectionString(Source));
            return await connection.QuerySingleOrDefaultAsync<string>(
                "SELECT State FROM PlayerShopOperations WHERE OperationId = @OperationId",
                new { OperationId = operationId });
        }

        private async Task<long> Revision(Guid customerGUID)
        {
            await using var connection = new NpgsqlConnection(_databases.ConnectionString(Source));
            return await connection.QuerySingleAsync<long>(
                "SELECT EconomyRevision FROM Characters WHERE CustomerGUID = @CustomerGUID AND CharName = @CharName",
                new { CustomerGUID = customerGUID, CharName });
        }

        private CharactersRepository Characters() =>
            new(Microsoft.Extensions.Options.Options.Create(new StorageOptions { OWSDBBackend = "postgres", OWSDBConnectionString = _databases.ConnectionString(Source) }), Microsoft.Extensions.Logging.Abstractions.NullLogger<CharactersRepository>.Instance);

        private CharacterOwnersRepository Owners() =>
            new(Microsoft.Extensions.Options.Options.Create(new StorageOptions { OWSDBBackend = "postgres", OWSDBConnectionString = _databases.ConnectionString(Source) }));

        // A character in OwningZone with an empty bag, claimed by a zone server; returns the owner token.
        private async Task<(Guid CustomerGUID, Guid Token)> SeedOwnedCharacter(bool sequencedSaves)
        {
            Guid customerGUID = await SeedCharacter();
            ClaimCharacterResult claim = await Owners().ClaimByName(customerGUID, CharName, OwningZone, sequencedSaves);
            Assert.True(claim.Success, claim.ErrorMessage);
            return (customerGUID, claim.OwnerToken);
        }

        // A character in OwningZone with an empty bag and no owner.
        private async Task<Guid> SeedCharacter()
        {
            Guid customerGUID = Guid.NewGuid();
            await using (var connection = new NpgsqlConnection(_databases.ConnectionString(Source)))
            {
                await connection.ExecuteAsync(
                    @"WITH C AS (
                          INSERT INTO Characters (CustomerGUID, CharName, X, Y, Z, ClassID)
                          VALUES (@CustomerGUID, @CharName, 0, 0, 0, 0)
                          RETURNING CharacterID),
                      I AS (
                          INSERT INTO CharInventory (CustomerGUID, CharacterID, InventoryName, InventorySize)
                          SELECT @CustomerGUID, CharacterID, 'Bag', 16 FROM C)
                      INSERT INTO CharOnMapInstance (CustomerGUID, CharacterID, MapInstanceID)
                      SELECT @CustomerGUID, CharacterID, @OwningZone FROM C",
                    new { CustomerGUID = customerGUID, CharName, OwningZone });
            }

            return customerGUID;
        }

        // Rows as a build from before AddCharacterSaveOrdering_2026-11-19.sql left them.
        private async Task SeedUnversionedRows(Guid customerGUID, (string Stat, int Value) stat, (string Quest, string Journal) quest)
        {
            await using var connection = new NpgsqlConnection(_databases.ConnectionString(Source));
            await connection.ExecuteAsync(
                @"INSERT INTO CharStats (CustomerGUID, CharacterID, StatIdentifier, Value)
                      SELECT CustomerGUID, CharacterID, @Stat, @Value FROM Characters WHERE CustomerGUID = @CustomerGUID;
                  INSERT INTO CharQuests (CustomerGUID, CharacterID, QuestIDTag, QuestJournalTagContainer, CustomData)
                      SELECT CustomerGUID, CharacterID, @Quest, @Journal, '' FROM Characters WHERE CustomerGUID = @CustomerGUID;",
                new { CustomerGUID = customerGUID, stat.Stat, stat.Value, quest.Quest, quest.Journal });
        }

        private async Task EndHandover(Guid customerGUID)
        {
            await using var connection = new NpgsqlConnection(_databases.ConnectionString(Source));
            await connection.ExecuteAsync(@"UPDATE CharacterOwners SET PreviousOwnerUntil = NOW() - INTERVAL '1 second'
                WHERE CustomerGUID = @CustomerGUID", new { CustomerGUID = customerGUID });
        }

        private async Task<int?> Stat(Guid customerGUID, string stat)
        {
            await using var connection = new NpgsqlConnection(_databases.ConnectionString(Source));
            return await connection.QuerySingleOrDefaultAsync<int?>(
                "SELECT Value FROM CharStats WHERE CustomerGUID = @CustomerGUID AND StatIdentifier = @Stat",
                new { CustomerGUID = customerGUID, Stat = stat });
        }

        private async Task<string> Journal(Guid customerGUID, string quest)
        {
            await using var connection = new NpgsqlConnection(_databases.ConnectionString(Source));
            return await connection.QuerySingleOrDefaultAsync<string>(
                "SELECT QuestJournalTagContainer FROM CharQuests WHERE CustomerGUID = @CustomerGUID AND QuestIDTag = @Quest",
                new { CustomerGUID = customerGUID, Quest = quest });
        }

        private static List<UpdateCharacterInventory> Bag(string item) =>
            new() { new UpdateCharacterInventory { ItemIDTag = item, Quantity = 1, InSlotNumber = 0, CustomData = "" } };

        private async Task<string[]> Items(Guid customerGUID)
        {
            await using var connection = new NpgsqlConnection(_databases.ConnectionString(Source));
            return (await connection.QueryAsync<string>(
                "SELECT ItemIDTag FROM CharInventoryItems WHERE CustomerGUID = @CustomerGUID ORDER BY InSlotNumber",
                new { CustomerGUID = customerGUID })).ToArray();
        }

        private async Task<long> StoredSaveSeq(Guid customerGUID)
        {
            await using var connection = new NpgsqlConnection(_databases.ConnectionString(Source));
            return await connection.QuerySingleAsync<long>(
                "SELECT InventorySaveSeq FROM Characters WHERE CustomerGUID = @CustomerGUID AND CharName = @CharName",
                new { CustomerGUID = customerGUID, CharName });
        }

        private async Task<long> StoredProgressSaveSeq(Guid customerGUID)
        {
            await using var connection = new NpgsqlConnection(_databases.ConnectionString(Source));
            return await connection.QuerySingleAsync<long>(
                "SELECT ProgressSaveSeq FROM Characters WHERE CustomerGUID = @CustomerGUID AND CharName = @CharName",
                new { CustomerGUID = customerGUID, CharName });
        }

        private async Task<int?> AbilityLevel(Guid customerGUID, string ability)
        {
            await using var connection = new NpgsqlConnection(_databases.ConnectionString(Source));
            return await connection.QuerySingleOrDefaultAsync<int?>(
                "SELECT CurrentAbilityLevel FROM CharAbilities WHERE CustomerGUID = @CustomerGUID AND AbilityIDTag = @Ability",
                new { CustomerGUID = customerGUID, Ability = ability });
        }
    }
}
