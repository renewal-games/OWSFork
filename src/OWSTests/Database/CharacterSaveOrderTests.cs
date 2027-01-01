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
    /// The stats, quests, abilities, currency and custom data saves are handled in the order they reach the Characters row lock,
    /// not the order the zone server sent them. A save that carries a SaveSeq is written only when that SaveSeq is above
    /// the one its owner last stored for the same part (CharacterSaveOrders), so a save that timed out on the zone server
    /// and arrives after its newer replacement changes nothing and is answered as a success. The bag has the same rule in
    /// <see cref="InventorySaveSeqTests"/>. Migrated schema only: CharacterSaveOrders is not in setup.sql.
    /// </summary>
    public class CharacterSaveOrderTests : IClassFixture<PostgresTestDatabases>
    {
        private const string CharName = "OrderTester";
        private const int FirstZone = 1;
        private const int SecondZone = 2;

        private readonly PostgresTestDatabases _databases;

        public CharacterSaveOrderTests(PostgresTestDatabases databases)
        {
            _databases = databases;
        }

        public static IEnumerable<object[]> Parts => new[] { "stats", "quests", "abilities", "currency", "customdata" }.Select(part => new object[] { part });

        [PostgresTheory]
        [MemberData(nameof(Parts))]
        public async Task OlderSaveAfterANewerOne_IsAnsweredAsSuccessAndWritesNothing(string part)
        {
            Guid customerGUID = await SeedCharacter();

            AssertSaved(await Save(part, customerGUID, 20, saveSeq: 2));
            AssertSaved(await Save(part, customerGUID, 10, saveSeq: 1));
            Assert.Equal("20", await Stored(part, customerGUID));

            // The same number again is the same save sent again.
            AssertSaved(await Save(part, customerGUID, 11, saveSeq: 2));
            Assert.Equal("20", await Stored(part, customerGUID));

            AssertSaved(await Save(part, customerGUID, 30, saveSeq: 3));
            Assert.Equal("30", await Stored(part, customerGUID));
            Assert.Equal(new[] { 3L }, await StoredOrders(customerGUID));
        }

        [PostgresTheory]
        [MemberData(nameof(Parts))]
        public async Task OlderSaveWaitingOnTheRowLockWhileANewerOneCommits_WritesNothing(string part)
        {
            // The order is read after the lock is granted, or the older save would still see it from before the newer one.
            Guid customerGUID = await SeedCharacter();

            await using var blocker = new NpgsqlConnection(ConnectionString);
            await blocker.OpenAsync();
            await using NpgsqlTransaction blockerTx = await blocker.BeginTransactionAsync();
            await blocker.ExecuteAsync("SELECT 1 FROM Characters WHERE CustomerGUID = @CustomerGUID FOR UPDATE",
                new { CustomerGUID = customerGUID }, blockerTx);

            // Postgres grants a row lock to its waiters in the order they queued, so the newer save goes first.
            Task<SuccessAndErrorMessage> newer = Save(part, customerGUID, 20, saveSeq: 2);
            await WaitUntilWaitingOnRowLock(1, newer);
            Task<SuccessAndErrorMessage> older = Save(part, customerGUID, 10, saveSeq: 1);
            await WaitUntilWaitingOnRowLock(2, older);
            await blockerTx.CommitAsync();

            AssertSaved(await newer);
            AssertSaved(await older);
            Assert.Equal("20", await Stored(part, customerGUID));
        }

        [PostgresTheory]
        [MemberData(nameof(Parts))]
        public async Task OlderSaveAfterTheLogout_DoesNotReplaceTheFinalOne(string part)
        {
            Guid customerGUID = await SeedCharacter();
            Guid token = (await Owners().ClaimByName(customerGUID, CharName, FirstZone)).OwnerToken;

            AssertSaved(await Save(part, customerGUID, 20, saveSeq: 2, token));
            Assert.True(await Characters().PlayerLogout(customerGUID, CharName, token));
            AssertSaved(await Save(part, customerGUID, 10, saveSeq: 1, token));

            Assert.Equal("20", await Stored(part, customerGUID));
        }

        [PostgresTheory]
        [MemberData(nameof(Parts))]
        public async Task SaveWithoutASaveSeq_IsLastWriteWinsAndLeavesTheOrder(string part)
        {
            Guid customerGUID = await SeedCharacter();

            AssertSaved(await Save(part, customerGUID, 10, saveSeq: null));
            Assert.Empty(await StoredOrders(customerGUID));

            AssertSaved(await Save(part, customerGUID, 50, saveSeq: 5));
            foreach (long? none in new long?[] { null, 0, -1 })
            {
                int value = 60 + (int)(none ?? 1);
                AssertSaved(await Save(part, customerGUID, value, none));
                Assert.Equal(value.ToString(), await Stored(part, customerGUID));
                Assert.Equal(new[] { 5L }, await StoredOrders(customerGUID));
            }
        }

        [PostgresFact]
        public async Task PartsAndCustomFields_AreOrderedApartFromEachOther()
        {
            Guid customerGUID = await SeedCharacter();
            AssertSaved(await Save("customdata", customerGUID, 90, saveSeq: 9, fieldName: "OtherField"));

            string[] parts = Parts.Select(part => (string)part[0]).ToArray();
            for (int i = 0; i < parts.Length; i++)
            {
                AssertSaved(await Save(parts[i], customerGUID, 10, saveSeq: parts.Length - i));
            }

            foreach (string part in parts)
            {
                Assert.Equal("10", await Stored(part, customerGUID));
            }
            Assert.Equal(new long[] { 1, 2, 3, 4, 5, 9 }, await StoredOrders(customerGUID));
        }

        [PostgresTheory]
        [MemberData(nameof(Parts))]
        public async Task NewOwner_WritesWithALowerSaveSeq_AndTheReplacedOwnersLateSaveDoesNot(string part)
        {
            Guid customerGUID = await SeedCharacter();
            Guid oldToken = (await Owners().ClaimByName(customerGUID, CharName, FirstZone)).OwnerToken;
            AssertSaved(await Save(part, customerGUID, 10, saveSeq: 1000, oldToken));

            ClaimCharacterResult claim = await Owners().ClaimByName(customerGUID, CharName, SecondZone);
            Assert.True(claim.HandoverSeconds > 0);

            // Until the new owner saves, the replaced owner's last save of a running handover still counts.
            AssertSaved(await Save(part, customerGUID, 11, saveSeq: 1001, oldToken));
            Assert.Equal("11", await Stored(part, customerGUID));

            AssertSaved(await Save(part, customerGUID, 20, saveSeq: 5, claim.OwnerToken));
            AssertSaved(await Save(part, customerGUID, 12, saveSeq: 1002, oldToken));
            Assert.Equal("20", await Stored(part, customerGUID));
        }

        [PostgresFact]
        public async Task SupersededCurrencySave_ReturnsTheStoredWalletAndLeavesTheRevision()
        {
            Guid customerGUID = await SeedCharacter();
            UpdateCharacterCurrencyResponse newer = await Characters().UpdateCharacterCurrency(customerGUID, CharName, 20, null, saveSeq: 2);
            UpdateCharacterCurrencyResponse older = await Characters().UpdateCharacterCurrency(customerGUID, CharName, 10, null, saveSeq: 1);

            Assert.True(older.Success);
            Assert.Equal("superseded", older.ReasonCode);
            Assert.Equal(20, older.AuthoritativeGold);
            Assert.Equal(newer.NewEconomyRevision, older.NewEconomyRevision);
        }

        [PostgresFact]
        public async Task DeletingTheCharacter_RemovesItsOrders()
        {
            Guid customerGUID = await SeedCharacter();
            AssertSaved(await Save("abilities", customerGUID, 10, saveSeq: 1));

            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.ExecuteAsync(@"DELETE FROM CharAbilities WHERE CustomerGUID = @CustomerGUID;
                DELETE FROM Characters WHERE CustomerGUID = @CustomerGUID", new { CustomerGUID = customerGUID });

            Assert.Empty(await StoredOrders(customerGUID));
        }

        // A superseded save is not a failure: the newer one is stored, so the zone server has nothing to send again.
        private static void AssertSaved(SuccessAndErrorMessage reply)
        {
            Assert.True(reply.Success, reply.ErrorMessage);
            Assert.True(string.IsNullOrEmpty(reply.ErrorMessage), reply.ErrorMessage);
        }

        // Through the request, as the zone server sends it, so these also cover that each one passes its SaveSeq on.
        private async Task<SuccessAndErrorMessage> Save(string part, Guid customerGUID, int value, long? saveSeq, Guid? token = null,
            string fieldName = "Field1")
        {
            var header = new HeaderCustomerGUID { CustomerGUID = customerGUID };
            switch (part)
            {
                case "stats":
                    var stats = new UpdateCharacterStatsRequest
                    {
                        CharacterName = CharName, OwnerToken = token, SaveSeq = saveSeq,
                        CharacterStats = new List<UpdateCharacterStats> { new() { StatIdentifier = "BaseLevel", Value = value } }
                    };
                    stats.SetData(Characters(), header);
                    return await stats.Handle();
                case "quests":
                    var quests = new UpdateCharacterQuestsRequest
                    {
                        CharacterName = CharName, OwnerToken = token, SaveSeq = saveSeq,
                        CharacterQuests = new List<UpdateCharacterQuest>
                        {
                            new() { QuestIDTag = "Quest1", QuestJournalTagContainer = value.ToString(), CustomData = "" }
                        }
                    };
                    quests.SetData(Characters(), header);
                    return await quests.Handle();
                case "abilities":
                    var abilities = new UpdateCharacterAbilitiesRequest
                    {
                        CharacterName = CharName, OwnerToken = token, SaveSeq = saveSeq,
                        CharacterAbilities = new List<CharacterAbilityDto>
                        {
                            new() { AbilityIdTag = "Ability1", CurrentAbilityLevel = value, ActualAbilityLevel = value, CustomData = "" }
                        }
                    };
                    abilities.SetData(Characters(), header);
                    return await abilities.Handle();
                case "currency":
                    var currency = new UpdateCharacterCurrencyRequest { CharacterName = CharName, OwnerToken = token, SaveSeq = saveSeq, Gold = value };
                    currency.SetData(Characters(), header, new EconomyOptions());
                    return await currency.Handle();
                case "customdata":
                    var customData = new AddOrUpdateCustomDataRequest
                    {
                        OwnerToken = token, SaveSeq = saveSeq,
                        addOrUpdateCustomCharacterData = new AddOrUpdateCustomCharacterData
                        {
                            CharacterName = CharName, CustomFieldName = fieldName, FieldValue = value.ToString()
                        }
                    };
                    customData.SetData(Characters(), header);
                    string refusal = await customData.Handle();
                    return new SuccessAndErrorMessage { Success = refusal == null, ErrorMessage = refusal };
                default:
                    throw new ArgumentOutOfRangeException(nameof(part));
            }
        }

        private async Task<string> Stored(string part, Guid customerGUID)
        {
            string sql = part switch
            {
                "stats" => "SELECT Value::TEXT FROM CharStats WHERE CustomerGUID = @CustomerGUID AND StatIdentifier = 'BaseLevel'",
                "quests" => "SELECT QuestJournalTagContainer FROM CharQuests WHERE CustomerGUID = @CustomerGUID AND QuestIDTag = 'Quest1'",
                "abilities" => "SELECT CurrentAbilityLevel::TEXT FROM CharAbilities WHERE CustomerGUID = @CustomerGUID AND AbilityIDTag = 'Ability1'",
                "currency" => "SELECT Gold::TEXT FROM Characters WHERE CustomerGUID = @CustomerGUID",
                "customdata" => "SELECT FieldValue FROM CustomCharacterData WHERE CustomerGUID = @CustomerGUID AND CustomFieldName = 'Field1'",
                _ => throw new ArgumentOutOfRangeException(nameof(part))
            };
            await using var connection = new NpgsqlConnection(ConnectionString);
            return await connection.QuerySingleAsync<string>(sql, new { CustomerGUID = customerGUID });
        }

        private async Task<long[]> StoredOrders(Guid customerGUID)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            return (await connection.QueryAsync<long>(
                "SELECT SaveSeq FROM CharacterSaveOrders WHERE CustomerGUID = @CustomerGUID ORDER BY SaveSeq",
                new { CustomerGUID = customerGUID })).ToArray();
        }

        // Each test class has its own database and runs its tests one at a time, so only these saves wait here.
        private async Task WaitUntilWaitingOnRowLock(int waiters, Task latest)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            for (int attempt = 0; attempt < 200; attempt++)
            {
                Assert.False(latest.IsCompleted, "The save finished while the character row lock was held.");
                int waiting = await connection.ExecuteScalarAsync<int>(@"SELECT COUNT(*)::INT FROM pg_stat_activity
                    WHERE datname = current_database() AND wait_event_type = 'Lock' AND query ILIKE '%FOR UPDATE%'");
                if (waiting >= waiters)
                {
                    return;
                }
                await Task.Delay(50);
            }
            throw new TimeoutException($"{waiters} saves never waited on the character row lock.");
        }

        private async Task<Guid> SeedCharacter()
        {
            Guid customerGUID = Guid.NewGuid();
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.ExecuteAsync(@"INSERT INTO Characters (CustomerGUID, CharName, X, Y, Z, ClassID)
                VALUES (@CustomerGUID, @CharName, 0, 0, 0, 0)", new { CustomerGUID = customerGUID, CharName });
            return customerGUID;
        }

        private string ConnectionString => _databases.ConnectionString(SchemaSource.Migrated);

        private StorageOptions Storage() => new() { OWSDBBackend = "postgres", OWSDBConnectionString = ConnectionString };

        private CharactersRepository Characters() => new(Microsoft.Extensions.Options.Options.Create(Storage()), Microsoft.Extensions.Logging.Abstractions.NullLogger<CharactersRepository>.Instance);

        private CharacterOwnersRepository Owners() => new(Microsoft.Extensions.Options.Options.Create(Storage()));
    }
}
