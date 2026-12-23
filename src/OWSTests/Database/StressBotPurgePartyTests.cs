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
using PartyServiceApp.Protos;
using Xunit;

namespace OWSTests.Database
{
    /// <summary>
    /// PurgeStressBots against party and shop writes running at the same time. The purge takes the bots' party fences,
    /// an advisory lock a party create or add takes for every character it puts into a party, then the Party row of every
    /// party a bot is in, which every party writer locks first. It decides which parties to delete only after the bots'
    /// memberships are gone, and it locks no bot's Characters row before its shop steps. Each test fixes the overlap with
    /// a row lock held by a gate connection, on independent connections at READ COMMITTED, so the result does not depend
    /// on timing. The purge exists only in the migrated schema.
    /// </summary>
    public class StressBotPurgePartyTests : IClassFixture<PostgresTestDatabases>
    {
        private const string RealEmail = "purge-party-real@example.com";

        private readonly PostgresTestDatabases _databases;

        // The purge and repository connections carry this name, so the lock-wait checks count only them.
        private readonly string _applicationName = "purge-party-" + Guid.NewGuid().ToString("N");

        // The shared migrated database unless a test gives itself one.
        private string _connectionString;

        public StressBotPurgePartyTests(PostgresTestDatabases databases) => _databases = databases;

        private string Db => _connectionString ??= _databases.ConnectionString(SchemaSource.Migrated);

        // A bot leads a party with no one else in it. The purge has read the bots' parties and is held at a later step
        // when the bot leader adds a real character. Before the fix the add committed, the purge made the new member
        // leader, removed the bot and then deleted the party from its earlier reading, leaving the real character in a
        // party that no longer exists. With it the add waits on the party lock and, once the purge commits, finds the
        // party gone.
        [PostgresFact]
        public async Task AddDuringPurge_IsRefused_AndLeavesNoMemberWithoutAParty()
        {
            Guid customer = Guid.NewGuid();
            await RegisterBot(Users(), customer, 1);
            int classId = await SeedClass(customer);
            await SeedCharacter(customer, BotEmail(1), "SSBot1", classId);
            await SeedCharacter(customer, null, "Real", classId);
            Guid partyGuid = await CreateParty(customer, "SSBot1");
            await PutOnMap(customer, "SSBot1");
            await AssertReadCommitted();

            await using var gate = new NpgsqlConnection(Db);
            await gate.OpenAsync();
            await using NpgsqlTransaction gateTx = await gate.BeginTransactionAsync();
            await LockMapRow(gate, gateTx, customer, "SSBot1");

            // Parked at its CharOnMapInstance step: past the point where it reads which parties the bots are in, before
            // the leader handover and the party delete.
            Task<List<(string What, long Removed)>> purge = Purge();
            await WaitForLockWaiters(1, purge);

            Task<PartyToSend> add = Characters().CreatePartyOrAddMember(customer, AddRequest(partyGuid, "SSBot1", "Real"));
            await WaitForFinishOrSecondWaiter(add);
            await gateTx.CommitAsync();
            await purge;
            Exception addFailure = (await Outcomes(add))[0];

            Assert.Equal(0, await Scalar<int>(@"SELECT COUNT(*)::INT FROM PartyMember PM
                WHERE PM.CustomerGUID = @Customer
                  AND NOT EXISTS (SELECT 1 FROM Party P WHERE P.CustomerGUID = PM.CustomerGUID AND P.PartyID = PM.PartyID)",
                new { Customer = customer }));
            Assert.Equal(0, await Scalar<int>("SELECT COUNT(*)::INT FROM PartyMember WHERE CustomerGUID = @Customer", new { Customer = customer }));
            Assert.Equal(0, await Scalar<int>("SELECT COUNT(*)::INT FROM Party WHERE CustomerGUID = @Customer", new { Customer = customer }));
            Assert.Equal(1, await Scalar<int>("SELECT COUNT(*)::INT FROM Characters WHERE CustomerGUID = @Customer", new { Customer = customer }));
            InvalidOperationException rejected = Assert.IsType<InvalidOperationException>(addFailure);
            Assert.Equal("Party was not found.", rejected.Message);
        }

        // A bot in no party creates one with a real member while the purge is held after its leader handover, at the
        // delete of the bots' memberships. Locking parties alone cannot stop this: the new party was never seen. Before
        // the fix the create committed, the purge removed nothing of it or only the bot leader, and the real member was
        // left in a party with no leader. With it the create waits on the bot's party fence, which the purge took before
        // reading any party, and then finds the bot gone.
        [PostgresFact]
        public async Task PartyCreatedByABotDuringPurge_IsRefused_AndLeavesNoPartyWithoutALeader()
        {
            Guid customer = Guid.NewGuid();
            await RegisterBot(Users(), customer, 1);
            int classId = await SeedClass(customer);
            await SeedCharacter(customer, BotEmail(1), "SSBot1", classId);
            await SeedCharacter(customer, BotEmail(1), "SSBot2", classId);
            await SeedCharacter(customer, null, "Real", classId);
            // SSBot1 alone in a party: the purge deletes its membership after the handover, which leaves this party alone.
            await CreateParty(customer, "SSBot1");
            await AssertReadCommitted();

            await using var gate = new NpgsqlConnection(Db);
            await gate.OpenAsync();
            await using NpgsqlTransaction gateTx = await gate.BeginTransactionAsync();
            Assert.Equal(1, (await gate.QueryAsync<int>(@"SELECT PM.CharacterID FROM PartyMember PM
                JOIN Characters C ON C.CustomerGUID = PM.CustomerGUID AND C.CharacterID = PM.CharacterID
                WHERE PM.CustomerGUID = @Customer AND C.CharName = 'SSBot1'
                FOR UPDATE OF PM", new { Customer = customer }, gateTx)).Count());

            Task<List<(string What, long Removed)>> purge = Purge();
            await WaitForLockWaiters(1, purge);

            var createRequest = new PartyToSend
            {
                CustomerGuid = customer.ToString(),
                PartyAction = PartyAction.MessageTypeCreate,
                PartyInfo = new PartyInfo(),
                PartyMembers =
                {
                    new PartyMemberInfo { CharName = "SSBot2", PartyLeader = true },
                    new PartyMemberInfo { CharName = "Real" }
                }
            };
            Task<PartyToSend> create = Characters().CreatePartyOrAddMember(customer, createRequest);
            await WaitForFinishOrSecondWaiter(create);
            await gateTx.CommitAsync();
            await purge;
            Exception createFailure = (await Outcomes(create))[0];

            Assert.Equal(0, await Scalar<int>(@"SELECT COUNT(*)::INT FROM PartyMember PM
                WHERE PM.CustomerGUID = @Customer
                  AND NOT EXISTS (SELECT 1 FROM Characters C WHERE C.CustomerGUID = PM.CustomerGUID AND C.CharacterID = PM.CharacterID)",
                new { Customer = customer }));
            Assert.Equal(0, await Scalar<int>(@"SELECT COUNT(*)::INT FROM Party P
                WHERE P.CustomerGUID = @Customer
                  AND NOT EXISTS (SELECT 1 FROM PartyMember PM
                                  WHERE PM.CustomerGUID = P.CustomerGUID AND PM.PartyID = P.PartyID AND PM.PartyLeader)",
                new { Customer = customer }));
            Assert.Equal(0, await Scalar<int>("SELECT COUNT(*)::INT FROM PartyMember WHERE CustomerGUID = @Customer", new { Customer = customer }));
            Assert.Equal(0, await Scalar<int>("SELECT COUNT(*)::INT FROM Party WHERE CustomerGUID = @Customer", new { Customer = customer }));
            InvalidOperationException rejected = Assert.IsType<InvalidOperationException>(createFailure);
            Assert.Equal("Party actor character was not found.", rejected.Message);
        }

        // A real character leads a party with no bot in it and adds a bot while the purge is held after it has deleted
        // the bots' memberships and decided which parties to delete, before it deletes the bots' characters. The purge
        // never locks this party: no bot was in it. Before the fix the add committed the bot's membership, which has no
        // foreign key to Characters, and the purge then deleted the bot's character under it. With it the add waits on
        // the bot's party fence and, once the purge commits, finds the bot gone; the real leader's party is untouched.
        [PostgresFact]
        public async Task BotAddedToARealPartyDuringPurge_IsRefused_AndLeavesNoMemberWithoutACharacter()
        {
            Guid customer = Guid.NewGuid();
            await RegisterBot(Users(), customer, 1);
            int classId = await SeedClass(customer);
            await SeedCharacter(customer, BotEmail(1), "SSBot1", classId);
            await SeedCharacter(customer, null, "Real", classId);
            Guid partyGuid = await CreateParty(customer, "Real");
            await ClaimOwner(customer, "SSBot1");
            await AssertReadCommitted();

            await using var gate = new NpgsqlConnection(Db);
            await gate.OpenAsync();
            await using NpgsqlTransaction gateTx = await gate.BeginTransactionAsync();
            Assert.Equal(1, (await gate.QueryAsync<int>(@"SELECT O.CharacterID FROM CharacterOwners O
                JOIN Characters C ON C.CustomerGUID = O.CustomerGUID AND C.CharacterID = O.CharacterID
                WHERE O.CustomerGUID = @Customer AND C.CharName = 'SSBot1'
                FOR UPDATE OF O", new { Customer = customer }, gateTx)).Count());

            // Parked at its CharacterOwners step: past the PartyMember and Party steps, before the Characters delete.
            Task<List<(string What, long Removed)>> purge = Purge();
            await WaitForLockWaiters(1, purge);

            Task<PartyToSend> add = Characters().CreatePartyOrAddMember(customer, AddRequest(partyGuid, "Real", "SSBot1"));
            await WaitForFinishOrSecondWaiter(add);
            await gateTx.CommitAsync();
            await purge;
            Exception addFailure = (await Outcomes(add))[0];

            Assert.Equal(0, await Scalar<int>(@"SELECT COUNT(*)::INT FROM PartyMember PM
                WHERE PM.CustomerGUID = @Customer
                  AND NOT EXISTS (SELECT 1 FROM Characters C WHERE C.CustomerGUID = PM.CustomerGUID AND C.CharacterID = PM.CharacterID)",
                new { Customer = customer }));
            string[] members = (await Query<string>(@"SELECT C.CharName || ':' || PM.PartyLeader::TEXT FROM PartyMember PM
                JOIN Party P ON P.CustomerGUID = PM.CustomerGUID AND P.PartyID = PM.PartyID
                JOIN Characters C ON C.CustomerGUID = PM.CustomerGUID AND C.CharacterID = PM.CharacterID
                WHERE PM.CustomerGUID = @Customer AND P.PartyGuid = @PartyGuid",
                new { Customer = customer, PartyGuid = partyGuid })).ToArray();
            Assert.Equal(new[] { "Real:true" }, members);
            InvalidOperationException rejected = Assert.IsType<InvalidOperationException>(addFailure);
            Assert.Equal("Party member character was not found.", rejected.Message);
        }

        // A bot leads a party with one real member, who leaves while the purge is held after reading the bots' parties.
        // Before the fix the leave committed with the bot still in the party, so it kept the Party row, and the purge had
        // already passed the party over as one with a real member: it removed the bot and left an empty party behind. With
        // it the leave waits on the party lock, then takes out the last member and the party with it.
        [PostgresFact]
        public async Task LastRealMemberLeavesDuringPurge_LeavesNoEmptyParty()
        {
            Guid customer = Guid.NewGuid();
            await RegisterBot(Users(), customer, 1);
            int classId = await SeedClass(customer);
            await SeedCharacter(customer, BotEmail(1), "SSBot1", classId);
            await SeedCharacter(customer, null, "Real", classId);
            Guid partyGuid = await CreateParty(customer, "SSBot1", "Real");
            await PutOnMap(customer, "SSBot1");
            await AssertReadCommitted();

            await using var gate = new NpgsqlConnection(Db);
            await gate.OpenAsync();
            await using NpgsqlTransaction gateTx = await gate.BeginTransactionAsync();
            await LockMapRow(gate, gateTx, customer, "SSBot1");

            // Parked at its CharOnMapInstance step, before the leader handover and the party delete.
            Task<List<(string What, long Removed)>> purge = Purge();
            await WaitForLockWaiters(1, purge);

            Task<PartyToSend> leave = Characters().LeaveParty(customer, new PartyToSend
            {
                PartyAction = PartyAction.MessageTypeLeave,
                PartyInfo = new PartyInfo { PartyGuid = partyGuid.ToString() },
                PartyMembers = { new PartyMemberInfo { CharName = "Real" } }
            });
            await WaitForFinishOrSecondWaiter(leave);
            await gateTx.CommitAsync();
            await purge;
            await leave;

            Assert.Equal(0, await Scalar<int>("SELECT COUNT(*)::INT FROM PartyMember WHERE CustomerGUID = @Customer", new { Customer = customer }));
            Assert.Equal(0, await Scalar<int>("SELECT COUNT(*)::INT FROM Party WHERE CustomerGUID = @Customer", new { Customer = customer }));
            Assert.Equal("Real", await Scalar<string>("SELECT CharName FROM Characters WHERE CustomerGUID = @Customer", new { Customer = customer }));
        }

        // A bot's shop is claimed while the purge runs. ClaimEscrow locks the shop, then its owner's Characters row. The
        // gate holds the shop, so the claim queues on it first and the purge, at its PlayerShops step, queues behind it.
        // A purge that locked the bots' Characters rows at its start held the owner's row there: once the gate opened,
        // the claim got the shop and waited for that row while the purge waited for the shop, and PostgreSQL aborted one
        // of them as a deadlock. With the party fence instead the claim gets the row, commits, and the purge then
        // deletes the shop and the bot.
        [PostgresFact]
        public async Task ShopClaimDuringPurge_BothFinish_WithoutADeadlock()
        {
            Guid customer = Guid.NewGuid();
            await RegisterBot(Users(), customer, 1);
            int classId = await SeedClass(customer);
            await SeedCharacter(customer, BotEmail(1), "SSBot1", classId);
            int botId = await Scalar<int>("SELECT CharacterID FROM Characters WHERE CustomerGUID = @Customer AND CharName = 'SSBot1'",
                new { Customer = customer });
            await Execute(@"INSERT INTO CharInventory (CustomerGUID, CharacterID, InventoryName, InventorySize)
                VALUES (@Customer, @CharacterID, 'Bag', 16)", new { Customer = customer, CharacterID = botId });
            long shopId = await Scalar<long>(@"INSERT INTO PlayerShops
                (CustomerGUID, OwnerCharacterID, OwnerUserGUID, OwnerCharName, ShopName, ZoneName, SaleStatus, ProceedsGoldPending)
                SELECT CustomerGUID, CharacterID, UserGUID, CharName, 'Bot Shop', 'TestMap', 'closed', 5
                FROM Characters WHERE CustomerGUID = @Customer AND CharacterID = @CharacterID
                RETURNING PlayerShopID", new { Customer = customer, CharacterID = botId });
            long revision = await Scalar<long>("SELECT EconomyRevision FROM Characters WHERE CustomerGUID = @Customer AND CharacterID = @CharacterID",
                new { Customer = customer, CharacterID = botId });
            await AssertReadCommitted();

            await using var gate = new NpgsqlConnection(Db);
            await gate.OpenAsync();
            await using NpgsqlTransaction gateTx = await gate.BeginTransactionAsync();
            Assert.Single(await gate.QueryAsync<long>("SELECT PlayerShopID FROM PlayerShops WHERE PlayerShopID = @PlayerShopID FOR UPDATE",
                new { PlayerShopID = shopId }, gateTx));

            Task<ClaimEscrowResult> claim = Shops().ClaimEscrow(customer, new ClaimEscrowInput
            {
                OperationId = Guid.NewGuid(), PlayerShopID = shopId, OwnerCharacterID = botId,
                ClaimGold = true, ClaimXp = true, ExpectedRevision = revision,
                PostClaimInventory = new List<UpdateCharacterInventory>()
            });
            await WaitForLockWaiters(1, claim);

            // Parked at its PlayerShops step, behind the claim.
            Task<List<(string What, long Removed)>> purge = Purge();
            await WaitForLockWaiters(2, claim, purge);
            await gateTx.CommitAsync();
            Exception[] failures = await Outcomes(claim, purge);

            Assert.Null(failures[0]);
            Assert.Null(failures[1]);
            ClaimEscrowResult claimed = await claim;
            Assert.True(claimed.Success, claimed.ReasonCode);
            Assert.Equal(5, claimed.GoldClaimed);
            Assert.Equal(0, await Scalar<int>("SELECT COUNT(*)::INT FROM PlayerShops WHERE PlayerShopID = @PlayerShopID", new { PlayerShopID = shopId }));
            Assert.Equal(0, await Scalar<int>("SELECT COUNT(*)::INT FROM Characters WHERE CustomerGUID = @Customer", new { Customer = customer }));
        }

        // A member who does not lead the party asks to add a character whose party fence another transaction holds
        // exclusive, as the purge or a character deletion would. The add must be refused from a read alone: had it fenced
        // its targets before checking leadership, any caller with a session could hold shared fences on characters it has
        // no say over, and here it would wait on the gate instead of failing. With a mutation ID the receipt check runs
        // first, so the screen sits after it; either way no target is fenced.
        [PostgresTheory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task NonLeaderAdd_IsRefused_BeforeFencingItsTarget(bool withMutationId)
        {
            Guid customer = Guid.NewGuid();
            int classId = await SeedClass(customer);
            await SeedCharacter(customer, null, "Leader", classId);
            await SeedCharacter(customer, null, "Member", classId);
            await SeedCharacter(customer, null, "Target", classId);
            Guid partyGuid = await CreateParty(customer, "Leader", "Member");
            int targetId = await Scalar<int>("SELECT CharacterID FROM Characters WHERE CustomerGUID = @Customer AND CharName = 'Target'",
                new { Customer = customer });

            await using var gate = new NpgsqlConnection(Db);
            await gate.OpenAsync();
            await using NpgsqlTransaction gateTx = await gate.BeginTransactionAsync();
            await gate.ExecuteAsync(OWSData.SQL.PostgresQueries.LockPartyCharacterExclusive, new { CharacterID = targetId }, gateTx);

            Task<PartyToSend> add = Characters().CreatePartyOrAddMember(customer, AddRequest(partyGuid, "Member", "Target"),
                withMutationId ? Guid.NewGuid() : null);
            Task finished = await Task.WhenAny(add, Task.Delay(TimeSpan.FromSeconds(15)));
            Assert.True(finished == add, "The add waited on the target's party fence.");
            Exception addFailure = (await Outcomes(add))[0];
            await gateTx.RollbackAsync();

            InvalidOperationException rejected = Assert.IsType<InvalidOperationException>(addFailure);
            Assert.Equal("Only the party leader can add members.", rejected.Message);
            string[] members = (await Query<string>(@"SELECT C.CharName FROM PartyMember PM
                JOIN Characters C ON C.CustomerGUID = PM.CustomerGUID AND C.CharacterID = PM.CharacterID
                WHERE PM.CustomerGUID = @Customer ORDER BY C.CharName", new { Customer = customer })).ToArray();
            Assert.Equal(new[] { "Leader", "Member" }, members);
        }

        // A party holds at most eight. A create naming the leader and seven others succeeds; one naming eight others is
        // refused before the repository looks up any of them, as is an add naming eight.
        [PostgresFact]
        public async Task RequestNamingMoreThanAPartyHolds_IsRefused()
        {
            Guid customer = Guid.NewGuid();
            int classId = await SeedClass(customer);
            string[] names = Enumerable.Range(0, 9).Select(i => $"Member{i}").ToArray();
            foreach (string name in names)
            {
                await SeedCharacter(customer, null, name, classId);
            }

            var oversized = new PartyToSend { CustomerGuid = customer.ToString(), PartyAction = PartyAction.MessageTypeCreate, PartyInfo = new PartyInfo() };
            oversized.PartyMembers.Add(new PartyMemberInfo { CharName = names[0], PartyLeader = true });
            oversized.PartyMembers.Add(names.Skip(1).Select(name => new PartyMemberInfo { CharName = name }));
            InvalidOperationException createRefused = await Assert.ThrowsAsync<InvalidOperationException>(
                () => Characters().CreatePartyOrAddMember(customer, oversized));
            Assert.Equal("Too many party members in one request.", createRefused.Message);
            Assert.Equal(0, await Scalar<int>("SELECT COUNT(*)::INT FROM Party WHERE CustomerGUID = @Customer", new { Customer = customer }));

            Guid partyGuid = await CreateParty(customer, names[0], names.Skip(1).Take(7).ToArray());
            Assert.Equal(8, await Scalar<int>("SELECT COUNT(*)::INT FROM PartyMember WHERE CustomerGUID = @Customer", new { Customer = customer }));

            PartyToSend oversizedAdd = AddRequest(partyGuid, names[0], names[8]);
            oversizedAdd.PartyMembers.Add(names.Skip(1).Take(7).Select(name => new PartyMemberInfo { CharName = name }));
            InvalidOperationException addRefused = await Assert.ThrowsAsync<InvalidOperationException>(
                () => Characters().CreatePartyOrAddMember(customer, oversizedAdd));
            Assert.Equal("Too many party members in one request.", addRefused.Message);
        }

        // A bot leads a party with two real members. The first real member's character deletion has removed its
        // membership but not committed when the purge runs. Before the fix the purge chose that member as the new
        // leader from what it could see, then skipped its row once the deletion committed, so the remaining member was
        // left in a party with no leader. With it the purge waits on the party lock the deletion holds, then hands the
        // lead to the member who is still there.
        [PostgresFact]
        public async Task MemberDeletionDuringPurge_LeavesTheSurvivingPartyALeader()
        {
            // A fresh migrated schema lacks some tables RemoveCharacter deletes from (CreateCharactersTableModificationScript
            // drops them and nothing recreates them), so give this test its own database with empty stand-ins.
            _connectionString = await _databases.CreateDatabaseAsync(SchemaSource.Migrated);
            await Execute(@"
                CREATE TABLE IF NOT EXISTS CharAbilityBars (CustomerGUID UUID, CharAbilityBarID INT, CharacterID INT);
                CREATE TABLE IF NOT EXISTS CharAbilityBarAbilities (CustomerGUID UUID, CharAbilityBarID INT);
                CREATE TABLE IF NOT EXISTS CharHasAbilities (CustomerGUID UUID, CharacterID INT);
                CREATE TABLE IF NOT EXISTS CharAbilities (CustomerGUID UUID, CharacterID INT);
                CREATE TABLE IF NOT EXISTS ChatGroupUsers (CustomerGUID UUID, CharacterID INT);
                CREATE TABLE IF NOT EXISTS PlayerGroupCharacters (CustomerGUID UUID, CharacterID INT);
                CREATE TABLE IF NOT EXISTS PlayerGroupMember (CustomerGUID UUID, CharacterID INT);
                CREATE TABLE IF NOT EXISTS CharOnMapInstance (CustomerGUID UUID, CharacterID INT, MapInstanceID INT);
                CREATE TABLE IF NOT EXISTS CustomCharacterData (CustomerGUID UUID, CharacterID INT);
                CREATE TABLE IF NOT EXISTS CharQuests (CustomerGUID UUID, CharacterID INT);", null);

            Guid customer = Guid.NewGuid();
            UsersRepository users = Users();
            Assert.True((await users.RegisterUser(customer, RealEmail, "pw", "Party", "User")).Success);
            PlayerLoginAndCreateSession login = await users.LoginAndCreateSession(customer, RealEmail, "pw");
            Assert.True(login.Authenticated, login.ErrorMessage);
            await RegisterBot(users, customer, 1);
            int classId = await SeedClass(customer);
            await SeedCharacter(customer, BotEmail(1), "SSBot1", classId);
            // RealA has the lower CharacterID, so it is the one the purge would hand the lead to.
            await SeedCharacter(customer, RealEmail, "RealA", classId);
            await SeedCharacter(customer, RealEmail, "RealB", classId);
            Guid partyGuid = await CreateParty(customer, "SSBot1", "RealA", "RealB");
            await PutOnMap(customer, "RealA");
            await AssertReadCommitted();

            await using var gate = new NpgsqlConnection(Db);
            await gate.OpenAsync();
            await using NpgsqlTransaction gateTx = await gate.BeginTransactionAsync();
            await LockMapRow(gate, gateTx, customer, "RealA");

            // Parked at its CharOnMapInstance delete, after it has removed RealA's membership.
            Task<SuccessAndErrorMessage> remove = users.RemoveCharacter(customer, login.UserSessionGuid.Value, "RealA");
            await WaitForLockWaiters(1, remove);

            Task<List<(string What, long Removed)>> purge = Purge();
            await WaitForLockWaiters(2, remove, purge);
            await gateTx.CommitAsync();
            SuccessAndErrorMessage removed = await remove;
            Assert.True(removed.Success, removed.ErrorMessage);
            await purge;

            Assert.Equal(1, await Scalar<int>("SELECT COUNT(*)::INT FROM Party WHERE CustomerGUID = @Customer AND PartyGuid = @PartyGuid",
                new { Customer = customer, PartyGuid = partyGuid }));
            string[] members = (await Query<string>(@"SELECT C.CharName || ':' || PM.PartyLeader::TEXT FROM PartyMember PM
                JOIN Party P ON P.CustomerGUID = PM.CustomerGUID AND P.PartyID = PM.PartyID
                JOIN Characters C ON C.CustomerGUID = PM.CustomerGUID AND C.CharacterID = PM.CharacterID
                WHERE PM.CustomerGUID = @Customer AND P.PartyGuid = @PartyGuid",
                new { Customer = customer, PartyGuid = partyGuid })).ToArray();
            Assert.Equal(new[] { "RealB:true" }, members);
        }

        private string RepositoryConnectionString => new NpgsqlConnectionStringBuilder(Db)
        {
            ApplicationName = _applicationName
        }.ConnectionString;

        private CharactersRepository Characters() =>
            new(Microsoft.Extensions.Options.Options.Create(new StorageOptions { OWSDBBackend = "postgres", OWSDBConnectionString = RepositoryConnectionString }));

        private UsersRepository Users() =>
            new(Microsoft.Extensions.Options.Options.Create(new StorageOptions { OWSDBBackend = "postgres", OWSDBConnectionString = RepositoryConnectionString }),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<UsersRepository>.Instance);

        private PlayerShopsRepository Shops() =>
            new(Microsoft.Extensions.Options.Options.Create(new StorageOptions { OWSDBBackend = "postgres", OWSDBConnectionString = RepositoryConnectionString }));

        private async Task<List<(string What, long Removed)>> Purge()
        {
            await using var connection = new NpgsqlConnection(RepositoryConnectionString);
            return (await connection.QueryAsync<(string What, long Removed)>("SELECT What, Removed FROM PurgeStressBots()")).ToList();
        }

        private static string BotEmail(int n) => $"ssbot{n}@stressbots.invalid";

        private static async Task RegisterBot(UsersRepository users, Guid customer, int n) =>
            Assert.True((await users.RegisterUser(customer, BotEmail(n), "pw", "Stress", "Bot")).Success);

        private static PartyToSend AddRequest(Guid partyGuid, string leader, string target) => new()
        {
            PartyAction = PartyAction.MessageTypeAdd,
            PartyInfo = new PartyInfo { PartyGuid = partyGuid.ToString() },
            PartyMembers =
            {
                new PartyMemberInfo { CharName = leader, PartyLeader = true },
                new PartyMemberInfo { CharName = target }
            }
        };

        private async Task<Guid> CreateParty(Guid customer, string leader, params string[] members)
        {
            var request = new PartyToSend
            {
                CustomerGuid = customer.ToString(),
                PartyAction = PartyAction.MessageTypeCreate,
                PartyInfo = new PartyInfo()
            };
            request.PartyMembers.Add(new PartyMemberInfo { CharName = leader, PartyLeader = true });
            request.PartyMembers.Add(members.Select(member => new PartyMemberInfo { CharName = member }));

            PartyToSend created = await Characters().CreatePartyOrAddMember(customer, request);
            return Guid.Parse(created.PartyInfo.PartyGuid);
        }

        private Task<int> SeedClass(Guid customer) => Scalar<int>(@"INSERT INTO Class (CustomerGUID, ClassName, StartingMapName, X, Y, Z)
            VALUES (@Customer, 'PurgeClass', 'TestMap', 0, 0, 0) RETURNING ClassID", new { Customer = customer });

        private Task SeedCharacter(Guid customer, string ownerEmail, string name, int classId) => Execute(
            @"INSERT INTO Characters (CustomerGUID, UserGUID, CharName, ClassID, X, Y, Z)
            VALUES (@Customer, (SELECT UserGUID FROM Users WHERE CustomerGUID = @Customer AND Email = @Email), @Name, @ClassID, 0, 0, 0)",
            new { Customer = customer, Email = ownerEmail, Name = name, ClassID = classId });

        // A row in a table both the purge and RemoveCharacter delete from, for the gate to hold.
        private Task PutOnMap(Guid customer, string charName) => Execute(
            @"INSERT INTO CharOnMapInstance (CustomerGUID, CharacterID, MapInstanceID)
            SELECT CustomerGUID, CharacterID, 1 FROM Characters WHERE CustomerGUID = @Customer AND CharName = @CharName",
            new { Customer = customer, CharName = charName });

        // A row in CharacterOwners, which the purge deletes after the party steps and before the characters.
        private Task ClaimOwner(Guid customer, string charName) => Execute(
            @"INSERT INTO CharacterOwners (CustomerGUID, CharacterID, OwnerToken, MapInstanceID, ClaimKind)
            SELECT CustomerGUID, CharacterID, gen_random_uuid(), 1, 1 FROM Characters WHERE CustomerGUID = @Customer AND CharName = @CharName",
            new { Customer = customer, CharName = charName });

        private static async Task LockMapRow(NpgsqlConnection gate, NpgsqlTransaction gateTx, Guid customer, string charName) =>
            Assert.Equal(1, (await gate.QueryAsync<int>(@"SELECT M.CharacterID FROM CharOnMapInstance M
                JOIN Characters C ON C.CustomerGUID = M.CustomerGUID AND C.CharacterID = M.CharacterID
                WHERE M.CustomerGUID = @Customer AND C.CharName = @CharName
                FOR UPDATE OF M", new { Customer = customer, CharName = charName }, gateTx)).Count());

        // The race is a READ COMMITTED one: the purge and the repository run at the server default.
        private async Task AssertReadCommitted()
        {
            await using var connection = new NpgsqlConnection(RepositoryConnectionString);
            await connection.OpenAsync();
            await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync();
            Assert.Equal("read committed", await connection.ExecuteScalarAsync<string>("SHOW transaction_isolation", transaction: transaction));
        }

        private Task<int> LockWaiters(NpgsqlConnection connection) => connection.ExecuteScalarAsync<int>(
            @"SELECT COUNT(*)::INT FROM pg_stat_activity
            WHERE datname = current_database() AND application_name = @ApplicationName AND wait_event_type = 'Lock'",
            new { ApplicationName = _applicationName });

        // Every operation must be parked on a lock before the gate opens, or the test would prove nothing about the race.
        private async Task WaitForLockWaiters(int expected, params Task[] operations)
        {
            await using var connection = new NpgsqlConnection(Db);
            for (int attempt = 0; attempt < 200; attempt++)
            {
                foreach (Task operation in operations.Where(operation => operation.IsCompleted))
                {
                    await operation;
                    Assert.Fail("An operation finished while the gate still held its lock.");
                }

                if (await LockWaiters(connection) >= expected)
                {
                    return;
                }
                await Task.Delay(50);
            }
            throw new TimeoutException($"Expected {expected} operation(s) to wait on a lock.");
        }

        // Without the purge's locks the party write has nothing to wait for and commits; with them it waits behind the
        // purge, which is the one other waiter. Either way the purge has not moved past the gate yet.
        private async Task WaitForFinishOrSecondWaiter(Task write)
        {
            await using var connection = new NpgsqlConnection(Db);
            for (int attempt = 0; attempt < 200; attempt++)
            {
                if (write.IsCompleted || await LockWaiters(connection) >= 2)
                {
                    return;
                }
                await Task.Delay(50);
            }
            throw new TimeoutException("The party write neither finished nor waited on a lock.");
        }

        private static async Task<Exception[]> Outcomes(params Task[] operations)
        {
            var failures = new List<Exception>();
            foreach (Task operation in operations)
            {
                try
                {
                    await operation;
                    failures.Add(null);
                }
                catch (Exception ex)
                {
                    failures.Add(ex);
                }
            }
            return failures.ToArray();
        }

        private async Task Execute(string sql, object parameters)
        {
            await using var connection = new NpgsqlConnection(Db);
            await connection.ExecuteAsync(sql, parameters);
        }

        private async Task<T> Scalar<T>(string sql, object parameters)
        {
            await using var connection = new NpgsqlConnection(Db);
            return await connection.QuerySingleAsync<T>(sql, parameters);
        }

        private async Task<IEnumerable<T>> Query<T>(string sql, object parameters)
        {
            await using var connection = new NpgsqlConnection(Db);
            return await connection.QueryAsync<T>(sql, parameters);
        }
    }
}
