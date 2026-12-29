using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Dapper;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using OWSData.Models.Composites;
using OWSData.Models.StoredProcs;
using OWSData.Repositories.Implementations.Postgres;
using OWSData.Repositories.Interfaces;
using OWSPublicAPI.DTOs;
using OWSPublicAPI.Requests.Users;
using OWSPublicAPI.Services;
using OWSShared.Grpc;
using OWSShared.Interfaces;
using OWSShared.Options;
using OWSTests.PublicAPI;
using Xunit;

namespace OWSTests.Database
{
    /// <summary>
    /// PurgeStressBots finds a bot's user_logout audit rows through the session in their Detail: the hash the login
    /// and logout handlers write, or the session GUID that older rows hold. The rows of real players stay. The purge exists only
    /// in the migrated schema.
    /// </summary>
    public class StressBotPurgeAuditTests : IClassFixture<PostgresTestDatabases>
    {
        private const string BotEmail = "ssstress1@stressbots.invalid";
        private const string RealEmail = "purge-audit-real@example.com";

        private readonly PostgresTestDatabases _databases;
        private readonly CustomerHeader _customer = new() { CustomerGUID = Guid.NewGuid() };

        public StressBotPurgeAuditTests(PostgresTestDatabases databases) => _databases = databases;

        [PostgresFact]
        public async Task Purge_RemovesTheRowsTheHandlersWriteForABot_KeepsARealPlayers()
        {
            await Register(BotEmail, "Stress");
            await Register(RealEmail, "Real");
            await Logout(await Login(BotEmail));
            await Logout(await Login(RealEmail));
            Assert.Equal(4, (await AuditRows()).Count);

            await Purge();

            Assert.Equal(new[] { (RealEmail, "user_login"), ("Real", "user_logout") }, await AuditRows());
        }

        // A bot that logged in before the session hash and logged out after it, and one from before it altogether.
        [PostgresFact]
        public async Task Purge_MatchesOlderRowsBySessionGuid()
        {
            await Register(BotEmail, "Stress");
            Guid older = Guid.NewGuid();
            Guid spanning = Guid.NewGuid();
            await Audit().Add(_customer.CustomerGUID, "publicapi", BotEmail, "user_login", "password", new { result = "ok", userSessionGuid = older });
            await Audit().Add(_customer.CustomerGUID, "publicapi", "Stress", "user_logout", null, new { userSessionGuid = older });
            await Audit().Add(_customer.CustomerGUID, "publicapi", BotEmail, "user_login", "password", new { result = "ok", userSessionGuid = spanning });
            await Logout(spanning); // No session row any more, so the actor is "unknown".
            Assert.Equal(4, (await AuditRows()).Count);

            await Purge();

            Assert.Empty(await AuditRows());
        }

        // The tag is 32 bits, so another player's session can have a bot's. The actor does not tell them apart: any expired
        // session logs out as "unknown", and a player can have a bot's first name.
        [PostgresTheory]
        [InlineData("unknown")]
        [InlineData("Stress")]
        [InlineData("Headless")]
        [InlineData("Real")]
        public async Task Purge_KeepsAnotherPlayersLogoutThatSharesABotsTag(string actor)
        {
            await Register(BotEmail, "Stress");
            Guid bot = await Login(BotEmail);
            await Audit().Add(_customer.CustomerGUID, "publicapi", actor, "user_logout", null,
                new { session = GrpcSessionAuth.SessionTag(bot), sessionHash = GrpcSessionAuth.SessionHash(Guid.NewGuid()) });

            await Purge();

            Assert.Equal(new[] { (actor, "user_logout") }, await AuditRows());
        }

        // A refused bot login and anyone's logout without a session both carry the tag "none" and no hash.
        [PostgresFact]
        public async Task Purge_KeepsLogoutsWithoutASession()
        {
            await Register(BotEmail, "Stress");
            await Audit().Add(_customer.CustomerGUID, "publicapi", BotEmail, "user_login", "password",
                new { result = "refused", session = GrpcSessionAuth.NoSessionTag, sessionHash = GrpcSessionAuth.SessionHash(Guid.Empty) });
            await Logout(Guid.Empty);

            await Purge();

            Assert.Equal(new[] { ("unknown", "user_logout") }, await AuditRows());
        }

        private string Db => _databases.ConnectionString(SchemaSource.Migrated);

        private UsersRepository Users() =>
            new(Microsoft.Extensions.Options.Options.Create(new StorageOptions { OWSDBBackend = "postgres", OWSDBConnectionString = Db }),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<UsersRepository>.Instance);

        private AuditRepository Audit() =>
            new(Microsoft.Extensions.Options.Options.Create(new StorageOptions { OWSDBConnectionString = Db }));

        private async Task Register(string email, string firstName)
        {
            SuccessAndErrorMessage registered = await Users().RegisterUser(_customer.CustomerGUID, email, "pw", firstName, "User");
            Assert.True(registered.Success, registered.ErrorMessage);
        }

        private async Task<Guid> Login(string email)
        {
            (ISanctionsRepository sanctions, Fake<ISanctionsRepository> sanctionsFake) = Fake<ISanctionsRepository>.Create();
            sanctionsFake.Handlers["GetActive"] = _ => Task.FromResult(new ActiveSanctions());
            (IConsoleSettingsRepository settings, Fake<IConsoleSettingsRepository> settingsFake) = Fake<IConsoleSettingsRepository>.Create();
            settingsFake.Handlers["GetAll"] = _ => Task.FromResult<IReadOnlyDictionary<string, string>>(
                new Dictionary<string, string> { [ConsoleSettingKeys.LoginsOpen] = "true" });

            UsersRepository users = Users();
            var request = new LoginAndCreateSessionRequest { Email = email, Password = "pw" };
            request.SetData(users, _customer, Audit(), new LoginGate(sanctions, settings, users));
            var login = Assert.IsType<PlayerLoginAndCreateSession>(Assert.IsType<OkObjectResult>(await request.Handle()).Value);
            Assert.True(login.Authenticated, login.ErrorMessage);
            return login.UserSessionGuid.Value;
        }

        private Task Logout(Guid session) =>
            new LogoutRequest(new LogoutDTO { UserSessionGUID = session }, Users(), _customer, Audit()).Handle();

        private async Task Purge()
        {
            await using var connection = new NpgsqlConnection(Db);
            await connection.ExecuteAsync("SELECT * FROM PurgeStressBots()");
        }

        private async Task<List<(string Actor, string Action)>> AuditRows()
        {
            await using var connection = new NpgsqlConnection(Db);
            return (await connection.QueryAsync<(string, string)>(
                "SELECT Actor, Action FROM AuditLog WHERE CustomerGUID = @CustomerGUID ORDER BY AuditLogID", _customer)).ToList();
        }

        private sealed class CustomerHeader : IHeaderCustomerGUID
        {
            public Guid CustomerGUID { get; set; }
        }
    }
}
