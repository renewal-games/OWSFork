using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Dapper;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using OWSData.Models.Composites;
using OWSData.Models.StoredProcs;
using OWSData.Repositories.Implementations;
using OWSData.Repositories.Implementations.Postgres;
using OWSData.Repositories.Interfaces;
using OWSPublicAPI.Requests.Users;
using OWSPublicAPI.Services;
using OWSShared.Interfaces;
using OWSShared.Options;
using OWSTests.PublicAPI;
using Xunit;

namespace OWSTests.Database
{
    /// <summary>
    /// A login refused by LoginGate (here a ban) keeps the account's live session, and an admitted login replaces it.
    /// The login functions used to delete the earlier sessions before the gate ran. Runs the real handlers, LoginGate and
    /// UsersRepository against both the fresh-install schema and the migrated one. The ban is a stand-in: setup.sql has
    /// no AccountSanctions table.
    /// </summary>
    public class LoginSessionReplaceTests : IClassFixture<PostgresTestDatabases>
    {
        private readonly PostgresTestDatabases _databases;

        public LoginSessionReplaceTests(PostgresTestDatabases databases)
        {
            _databases = databases;
        }

        [PostgresTheory]
        [InlineData(SchemaSource.SetupSql)]
        [InlineData(SchemaSource.Migrated)]
        public async Task PasswordLogin_RefusedByBan_KeepsTheLiveSession(SchemaSource source)
        {
            var env = new Env(_databases.ConnectionString(source));
            Assert.True((await env.Users.RegisterUser(env.CustomerGUID, "player@example.com", "pw", "P", "L")).Success);

            Guid live = Admitted(await env.PasswordLogin("player@example.com"));
            Guid userGUID = await env.UserOf(live);
            env.Banned = true;

            PlayerLoginAndCreateSession refused = await env.PasswordLogin("player@example.com");

            Assert.False(refused.Authenticated);
            Assert.Equal(new[] { live }, await env.SessionsOf(userGUID));

            env.Banned = false;
            Guid replacement = Admitted(await env.PasswordLogin("player@example.com"));

            Assert.Equal(new[] { replacement }, await env.SessionsOf(userGUID));
        }

        [PostgresTheory]
        [InlineData(SchemaSource.SetupSql)]
        [InlineData(SchemaSource.Migrated)]
        public async Task SteamLogin_RefusedByBan_KeepsTheLiveSession(SchemaSource source)
        {
            var env = new Env(_databases.ConnectionString(source));

            Guid live = Admitted(await env.SteamLogin("76561198000000077"));
            Guid userGUID = await env.UserOf(live);
            env.Banned = true;

            PlayerLoginAndCreateSession refused = await env.SteamLogin("76561198000000077");

            Assert.False(refused.Authenticated);
            Assert.Equal(new[] { live }, await env.SessionsOf(userGUID));

            env.Banned = false;
            Guid replacement = Admitted(await env.SteamLogin("76561198000000077"));

            Assert.Equal(new[] { replacement }, await env.SessionsOf(userGUID));
        }

        [PostgresTheory]
        [InlineData(SchemaSource.SetupSql)]
        [InlineData(SchemaSource.Migrated)]
        public async Task EndEarlierSessions_EndsOnlyOlderSessionsOfTheSameAccount(SchemaSource source)
        {
            var env = new Env(_databases.ConnectionString(source));
            Assert.True((await env.Users.RegisterUser(env.CustomerGUID, "player@example.com", "pw", "P", "L")).Success);
            Assert.True((await env.Users.RegisterUser(env.CustomerGUID, "other@example.com", "pw", "O", "L")).Success);

            // The login functions alone leave earlier sessions in place.
            Guid first = await env.RawLogin("player@example.com");
            Guid second = await env.RawLogin("player@example.com");
            Guid third = await env.RawLogin("player@example.com");
            Guid other = await env.RawLogin("other@example.com");
            Guid userGUID = await env.UserOf(first);
            Assert.Equal(new[] { first, second, third }, await env.SessionsOf(userGUID));

            // A slower request for the second login must not end the newer third session.
            EarlierSessionsEnded afterSecond = await env.Users.EndEarlierSessions(env.CustomerGUID, second);
            Assert.True(afterSecond.KeptSessionLive);
            Assert.Equal(new[] { first }, afterSecond.Ended);
            EarlierSessionsEnded afterThird = await env.Users.EndEarlierSessions(env.CustomerGUID, third);
            Assert.True(afterThird.KeptSessionLive);
            Assert.Equal(new[] { second }, afterThird.Ended);

            Assert.Equal(new[] { third }, await env.SessionsOf(userGUID));
            Assert.Equal(new[] { other }, await env.SessionsOf(await env.UserOf(other)));

            // A kept session that no longer exists ends nothing.
            EarlierSessionsEnded unknown = await env.Users.EndEarlierSessions(env.CustomerGUID, Guid.NewGuid());
            Assert.False(unknown.KeptSessionLive);
            Assert.Empty(unknown.Ended);
        }

        [PostgresTheory]
        [InlineData(SchemaSource.SetupSql)]
        [InlineData(SchemaSource.Migrated)]
        public async Task EndEarlierSessions_WhileANewerLoginIsEndingTheKeptSession_WaitsForIt_AndEndsNothing(SchemaSource source)
        {
            var env = new Env(_databases.ConnectionString(source));
            Assert.True((await env.Users.RegisterUser(env.CustomerGUID, "player@example.com", "pw", "P", "L")).Success);

            Guid oldest = await env.RawLogin("player@example.com");
            Guid older = await env.RawLogin("player@example.com");
            Guid newer = await env.RawLogin("player@example.com");
            Guid userGUID = await env.UserOf(older);

            // The newer login's admission is deleting the older session and has not committed yet.
            await using var newerLogin = await env.OpenConnection();
            await using var newerAdmission = await newerLogin.BeginTransactionAsync();
            await newerLogin.ExecuteAsync("DELETE FROM UserSessions WHERE UserSessionGUID = @Older", new { Older = older }, newerAdmission);

            // The older login's admission starts now. It must wait for the newer one rather than check a row that is
            // about to go, or it would end the oldest session and be admitted with a dead GUID.
            Task<EarlierSessionsEnded> olderAdmission = env.Users.EndEarlierSessions(env.CustomerGUID, older);
            await env.UntilLockWaits(1, olderAdmission);
            await newerAdmission.CommitAsync();

            EarlierSessionsEnded result = await olderAdmission;
            Assert.False(result.KeptSessionLive);
            Assert.Empty(result.Ended);
            Assert.Equal(new[] { oldest, newer }, await env.SessionsOf(userGUID));
        }

        [PostgresTheory]
        [InlineData(SchemaSource.SetupSql)]
        [InlineData(SchemaSource.Migrated)]
        public async Task OverlappingLogins_AdmittedWhileTheNewerOneIsEndingAnEarlierSession_DoNotDeadlock(SchemaSource source)
        {
            var env = new Env(_databases.ConnectionString(source));
            Assert.True((await env.Users.RegisterUser(env.CustomerGUID, "player@example.com", "pw", "P", "L")).Success);

            Guid existing = await env.RawLogin("player@example.com");
            Guid older = await env.RawLogin("player@example.com");
            Guid newer = await env.RawLogin("player@example.com");
            Guid userGUID = await env.UserOf(existing);

            // Deleting the existing session waits, with its row locked, until this test lets go of the gate.
            const long gateKey = 318;
            await using var gate = await env.OpenConnection();
            await gate.ExecuteAsync("SELECT pg_advisory_lock(@Key)", new { Key = gateKey });
            await env.Execute(@"CREATE FUNCTION TestHoldSessionDelete() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN PERFORM pg_advisory_xact_lock_shared(" + gateKey + @"); RETURN OLD; END $$");
            await env.Execute(@"CREATE TRIGGER TestHoldSessionDelete BEFORE DELETE ON UserSessions FOR EACH ROW
                WHEN (OLD.UserSessionGUID = '" + existing.ToString("D") + "'::UUID) EXECUTE FUNCTION TestHoldSessionDelete()");
            try
            {
                // The newer login is ending the existing session and has the older one still to end. The older login has
                // passed its first read and now also wants to end the existing session. If it holds its own row while it
                // waits, each login waits for the other and PostgreSQL aborts one of them.
                Task<(string Result, string Message)> newerAdmission = env.Admit(newer);
                Assert.True(await env.UntilLockWaits(1, newerAdmission));
                Task<(string Result, string Message)> olderAdmission = env.Admit(older);
                Assert.True(await env.UntilLockWaits(2, olderAdmission));
                await gate.ExecuteAsync("SELECT pg_advisory_unlock(@Key)", new { Key = gateKey });

                Assert.Equal((null, null), await newerAdmission);
                Assert.Equal(("session_replaced", LoginGate.ReplacedMessage), await olderAdmission);
            }
            finally
            {
                await gate.ExecuteAsync("SELECT pg_advisory_unlock_all()");
                await env.Execute("DROP TRIGGER TestHoldSessionDelete ON UserSessions");
                await env.Execute("DROP FUNCTION TestHoldSessionDelete()");
            }

            Assert.Equal(new[] { newer }, await env.SessionsOf(userGUID));
        }

        [PostgresTheory]
        [InlineData(SchemaSource.SetupSql)]
        [InlineData(SchemaSource.Migrated)]
        public async Task AdmissionFailingBeforeItCommits_KeepsTheEarlierSession(SchemaSource source)
        {
            var env = new Env(_databases.ConnectionString(source));
            Assert.True((await env.Users.RegisterUser(env.CustomerGUID, "player@example.com", "pw", "P", "L")).Success);

            Guid older = await env.RawLogin("player@example.com");
            Guid newer = await env.RawLogin("player@example.com");
            Guid userGUID = await env.UserOf(older);

            // Deleting the older row fails, after the newer session has been checked and locked in the same statement.
            await env.Execute(@"CREATE FUNCTION TestFailSessionDelete() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN RAISE EXCEPTION 'simulated failure ending an earlier session'; END $$");
            await env.Execute(@"CREATE TRIGGER TestFailSessionDelete BEFORE DELETE ON UserSessions FOR EACH ROW
                WHEN (OLD.UserSessionGUID = '" + older.ToString("D") + "'::UUID) EXECUTE FUNCTION TestFailSessionDelete()");
            try
            {
                Assert.Equal(("unavailable", LoginGate.UnavailableMessage), await env.Admit(newer));
            }
            finally
            {
                await env.Execute("DROP TRIGGER TestFailSessionDelete ON UserSessions");
                await env.Execute("DROP FUNCTION TestFailSessionDelete()");
            }

            // Nothing the statement did is kept: the older session stays, and the refused newer one is logged out.
            Assert.Equal(new[] { older }, await env.SessionsOf(userGUID));
        }

        [PostgresTheory]
        [InlineData(SchemaSource.SetupSql)]
        [InlineData(SchemaSource.Migrated)]
        public async Task OverlappingLogins_TheOlderAdmittedLast_IsRefusedAsReplaced(SchemaSource source)
        {
            var env = new Env(_databases.ConnectionString(source));
            Assert.True((await env.Users.RegisterUser(env.CustomerGUID, "player@example.com", "pw", "P", "L")).Success);

            // Two logins on one account; the newer one's request is admitted first and ends the older session.
            Guid older = await env.RawLogin("player@example.com");
            Guid newer = await env.RawLogin("player@example.com");
            Guid userGUID = await env.UserOf(older);
            Assert.Null((await env.Admit(newer)).Result);

            // Without the check, this was admitted and its login answered with a session that no longer resolves.
            Assert.Equal(("session_replaced", LoginGate.ReplacedMessage), await env.Admit(older));

            Assert.Null(await env.Users.GetUserSession(env.CustomerGUID, older));
            Assert.Equal(new[] { newer }, await env.SessionsOf(userGUID));
        }

        [PostgresTheory]
        [InlineData(SchemaSource.SetupSql)]
        [InlineData(SchemaSource.Migrated)]
        public async Task OverlappingLogins_StaleCachedCopyOfTheEndedSession_IsStillRefusedAsReplaced(SchemaSource source)
        {
            var env = new Env(_databases.ConnectionString(source));
            Assert.True((await env.Users.RegisterUser(env.CustomerGUID, "player@example.com", "pw", "P", "L")).Success);

            Guid older = await env.RawLogin("player@example.com");
            Guid newer = await env.RawLogin("player@example.com");
            Guid userGUID = await env.UserOf(older);

            // The session cache in front of the database, holding a copy of the older session. It is a fake of its own
            // rather than UserSessionRepository, whose circuit breaker is static and is tripped on purpose by the cache
            // tests running in parallel: a tripped breaker here would skip the cache and hide the stale copy.
            GetUserSession staleCopy = await env.Users.GetUserSession(env.CustomerGUID, older);
            Assert.NotNull(staleCopy);
            (IUserSessionRepository cache, Fake<IUserSessionRepository> cacheFake) = Fake<IUserSessionRepository>.Create();
            cacheFake.Handlers["TryGetUserSession"] = args => Task.FromResult((Guid)args[1] == older ? staleCopy : null);
            cacheFake.Handlers["TryGetUserSessionGeneration"] = _ => Task.FromResult<string>(null);
            cacheFake.Handlers["StartUserSessionGeneration"] = _ => Task.FromResult<string>(null);
            cacheFake.Handlers["SetUserSession"] = _ => Task.CompletedTask;
            cacheFake.Handlers["RemoveUserSession"] = _ => Task.CompletedTask;
            cacheFake.Handlers["RevokeUserSession"] = _ => Task.CompletedTask;
            var cacheOptions = Microsoft.Extensions.Options.Options.Create(new UserSessionCacheOptions { Enabled = true, SessionTtlSeconds = 60 });
            var cachedUsers = new CachingUsersRepository(env.Users, cache, cacheOptions);

            // The newer login's admission deletes the older row in PostgreSQL. Its eviction from the cache comes after
            // the delete, and a failed one is only logged; here it has not happened, so the cached copy stays.
            Assert.Equal(new[] { older }, (await env.Users.EndEarlierSessions(env.CustomerGUID, newer)).Ended);
            Assert.NotNull(await cachedUsers.GetUserSession(env.CustomerGUID, older));

            // The older login's request reaches the gate now.
            PlayerLoginAndCreateSession login = await env.PasswordLoginOf(older, cachedUsers);

            Assert.False(login.Authenticated);
            Assert.Equal(Guid.Empty, login.UserSessionGuid);
            Assert.Equal(LoginGate.ReplacedMessage, login.ErrorMessage);
            Assert.Equal(new[] { newer }, await env.SessionsOf(userGUID));
        }

        private static Guid Admitted(PlayerLoginAndCreateSession login)
        {
            Assert.True(login.Authenticated, login.ErrorMessage);
            Assert.True(login.UserSessionGuid.HasValue && login.UserSessionGuid.Value != Guid.Empty);
            return login.UserSessionGuid.Value;
        }

        private sealed class Env
        {
            private readonly string _connectionString;
            private readonly IAuditRepository _audit;
            private readonly LoginGate _gate;
            private readonly ISanctionsRepository _sanctions;
            private readonly IConsoleSettingsRepository _settings;
            private readonly IHeaderCustomerGUID _customer;
            private readonly Fake<ISteamAuthService> _steamFake;
            private readonly ISteamAuthService _steam;

            public Env(string connectionString)
            {
                _connectionString = connectionString;
                var storage = Microsoft.Extensions.Options.Options.Create(new StorageOptions { OWSDBBackend = "postgres", OWSDBConnectionString = connectionString });
                Users = new UsersRepository(storage, Microsoft.Extensions.Logging.Abstractions.NullLogger<UsersRepository>.Instance);
                _customer = new CustomerHeader { CustomerGUID = Guid.NewGuid() };

                (_sanctions, Fake<ISanctionsRepository> sanctionsFake) = Fake<ISanctionsRepository>.Create();
                sanctionsFake.Handlers["GetActive"] = _ => Task.FromResult(new ActiveSanctions
                {
                    Ban = Banned ? new Sanction { Kind = SanctionKinds.Ban, Active = true, Reason = "test" } : null
                });

                // ConsoleSettings is one table for the whole database behind a static cache, so maintenance stays a fake.
                (_settings, Fake<IConsoleSettingsRepository> settingsFake) = Fake<IConsoleSettingsRepository>.Create();
                settingsFake.Handlers["GetAll"] = _ => Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>());

                (_audit, Fake<IAuditRepository> auditFake) = Fake<IAuditRepository>.Create();
                auditFake.Handlers["Add"] = _ => Task.CompletedTask;

                (_steam, _steamFake) = Fake<ISteamAuthService>.Create();
                _steamFake.Handlers["GetPersonaName"] = _ => Task.FromResult("Persona");

                _gate = new LoginGate(_sanctions, _settings, Users);
            }

            public UsersRepository Users { get; }
            public bool Banned { get; set; }
            public Guid CustomerGUID => _customer.CustomerGUID;

            public async Task<PlayerLoginAndCreateSession> PasswordLogin(string email)
            {
                var request = new LoginAndCreateSessionRequest { Email = email, Password = "pw" };
                request.SetData(Users, _customer, _audit, _gate);
                return Body(await request.Handle());
            }

            public async Task<PlayerLoginAndCreateSession> SteamLogin(string steamId)
            {
                _steamFake.Handlers["ValidateAuthTicket"] = _ => Task.FromResult(new SteamTicketValidationResult { IsValid = true, SteamId = steamId });
                var request = new SteamLoginAndCreateSessionRequest { SteamAuthTicket = "00" };
                request.SetData(Users, _steam, _customer, _audit, _gate);
                return Body(await request.Handle());
            }

            /// <summary>The login function alone, without LoginGate or EndEarlierSessions.</summary>
            public async Task<Guid> RawLogin(string email) => Admitted(await Users.LoginAndCreateSession(CustomerGUID, email, "pw"));

            public Task<(string Result, string Message)> Admit(Guid userSessionGUID) => _gate.AdmitNewSession(CustomerGUID, userSessionGUID);

            /// <summary>
            /// The password handler for a login whose login function created userSessionGUID, admitted by a LoginGate
            /// over gateUsers.
            /// </summary>
            public async Task<PlayerLoginAndCreateSession> PasswordLoginOf(Guid userSessionGUID, IUsersRepository gateUsers)
            {
                (IUsersRepository login, Fake<IUsersRepository> loginFake) = Fake<IUsersRepository>.Create();
                loginFake.Handlers["LoginAndCreateSession"] = _ => Task.FromResult(
                    new PlayerLoginAndCreateSession { Authenticated = true, UserSessionGuid = userSessionGUID, ErrorMessage = "" });
                var request = new LoginAndCreateSessionRequest { Email = "player@example.com", Password = "pw" };
                request.SetData(login, _customer, _audit, new LoginGate(_sanctions, _settings, gateUsers));
                return Body(await request.Handle());
            }

            public async Task<Guid> UserOf(Guid userSessionGUID)
            {
                GetUserSession session = await Users.GetUserSession(CustomerGUID, userSessionGUID);
                Assert.NotNull(session);
                return session.UserGuid.Value;
            }

            public async Task<NpgsqlConnection> OpenConnection()
            {
                var connection = new NpgsqlConnection(_connectionString);
                await connection.OpenAsync();
                return connection;
            }

            public async Task Execute(string sql)
            {
                await using var connection = new NpgsqlConnection(_connectionString);
                await connection.ExecuteAsync(sql);
            }

            /// <summary>
            /// True once this many backends in this database wait on a lock; false if pending finishes first or 10 s pass.
            /// </summary>
            public async Task<bool> UntilLockWaits(int count, Task pending)
            {
                await using var connection = await OpenConnection();
                DateTime deadline = DateTime.UtcNow.AddSeconds(10);
                while (!pending.IsCompleted && DateTime.UtcNow < deadline)
                {
                    int waiting = await connection.ExecuteScalarAsync<int>(
                        "SELECT COUNT(*)::INT FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'");
                    if (waiting >= count)
                    {
                        return true;
                    }
                    await Task.Delay(20);
                }
                return false;
            }

            /// <summary>The account's sessions, oldest first.</summary>
            public async Task<Guid[]> SessionsOf(Guid userGUID)
            {
                await using var connection = new NpgsqlConnection(_connectionString);
                return (await connection.QueryAsync<Guid>(
                    "SELECT UserSessionGUID FROM UserSessions WHERE UserGUID = @UserGUID ORDER BY LoginDate, UserSessionGUID",
                    new { UserGUID = userGUID })).ToArray();
            }

            private static PlayerLoginAndCreateSession Body(IActionResult result) =>
                Assert.IsType<PlayerLoginAndCreateSession>(Assert.IsType<OkObjectResult>(result).Value);
        }

        private sealed class CustomerHeader : IHeaderCustomerGUID
        {
            public Guid CustomerGUID { get; set; }
        }
    }
}
