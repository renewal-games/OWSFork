using System;
using System.Threading.Tasks;
using Dapper;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Npgsql;
using OWSData.Models;
using OWSData.Models.Composites;
using OWSData.Repositories.Implementations.Postgres;
using OWSManagement.Auth;
using OWSManagement.Controllers;
using OWSShared.Options;
using Xunit;

namespace OWSTests.Database
{
    public class BanKickTests : IClassFixture<PostgresTestDatabases>
    {
        private readonly Guid _customer = Guid.NewGuid();
        private readonly Guid _user = Guid.NewGuid();
        private readonly string _connectionString;
        private readonly SanctionsRepository _sanctions;
        private readonly ZoneOpsRepository _zoneOps;
        private readonly PlayersController _controller;

        public BanKickTests(PostgresTestDatabases databases)
        {
            _connectionString = databases.ConnectionString(SchemaSource.Migrated);
            var options = new OptionsWrapper<StorageOptions>(new() { OWSDBConnectionString = _connectionString });
            _sanctions = new SanctionsRepository(options);
            _zoneOps = new ZoneOpsRepository(options);
            var queries = new ConsoleQueriesRepository(options);
            var admin = new ConsoleStaffUser { UserGUID = Guid.NewGuid(), Role = UserRoles.Admin };
            _controller = new PlayersController(queries, _sanctions, _zoneOps, null, null, null, null, null,
                new OptionsWrapper<ManagementOptions>(new()), new ConsoleCustomer(_customer.ToString(), queries))
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext { User = ConsoleAuth.CreatePrincipal(admin) }
                }
            };
        }

        [PostgresFact]
        public async Task PlainKickIsDeliverableForTwoMinutesWithoutABan()
        {
            await SeedOnlineCharacter();
            Assert.IsType<OkObjectResult>(await _controller.AddCommand("Ada", new() { Command = ZoneCommandNames.Kick }));

            ZoneCommand kick = Assert.Single(await _zoneOps.TakePendingCommands(_customer, 1));
            Assert.Equal(TimeSpan.FromMinutes(2), kick.ExpiresAt - kick.CreateDate);
        }

        [PostgresFact]
        public async Task FirstSyncAfterThreeMinutes_DeliversOnlyBanKick()
        {
            await SeedOnlineCharacter();
            Assert.IsType<OkObjectResult>(await _controller.AddCommand("Ada", new() { Command = ZoneCommandNames.Kick }));
            await Ban();
            await using var connection = new NpgsqlConnection(_connectionString);
            Assert.Equal(2, await connection.ExecuteAsync(@"UPDATE ZoneCommands
                SET CreateDate = CreateDate - INTERVAL '3 minutes', ExpiresAt = ExpiresAt - INTERVAL '3 minutes'
                WHERE CustomerGUID = @Customer", new { Customer = _customer }));

            ZoneCommand kick = Assert.Single(await _zoneOps.TakePendingCommands(_customer, 1));
            Assert.Equal(ZoneCommandNames.Kick, kick.Command);
            Assert.Contains("sanctionId", kick.Args);
        }

        [PostgresTheory]
        [InlineData("revoke")]
        [InlineData("revoke active")]
        [InlineData("expire")]
        [InlineData("change owner")]
        public async Task KickRequiresActiveBanOnCurrentAccount(string change)
        {
            await SeedOnlineCharacter();
            await Ban();
            Assert.Single(await _zoneOps.GetRecentCommands(_customer, "Ada", 10));
            await using var connection = new NpgsqlConnection(_connectionString);
            switch (change)
            {
                case "revoke":
                    var ban = (await _sanctions.GetActive(_customer, _user)).Ban;
                    Assert.True(await _sanctions.Revoke(_customer, ban.SanctionID, "admin"));
                    break;
                case "revoke active":
                    Assert.Equal(1, await _sanctions.RevokeActive(_customer, _user, SanctionKinds.Ban, "admin"));
                    break;
                case "expire":
                    await connection.ExecuteAsync("UPDATE AccountSanctions SET ExpiresAt = NOW() WHERE CustomerGUID = @Customer",
                        new { Customer = _customer });
                    break;
                case "change owner":
                    await connection.ExecuteAsync(@"
                        INSERT INTO Users (UserGUID, CustomerGUID, FirstName, LastName, Email, PasswordHash, Role)
                        VALUES (@Owner, @Customer, 'New', 'Owner', 'owner@example.com', '', 'Player');
                        UPDATE Characters SET UserGUID = @Owner WHERE CustomerGUID = @Customer",
                        new { Customer = _customer, Owner = Guid.NewGuid() });
                    break;
            }

            Assert.Empty(await _zoneOps.TakePendingCommands(_customer, 1));
        }

        [PostgresFact]
        public async Task MalformedSanctionId_SkipsOnlyThatKick()
        {
            await SeedOnlineCharacter();
            await _zoneOps.AddCommand(_customer, null, "Ada", ZoneCommandNames.Kick,
                """{"sanctionId":"invalid"}""", "admin", TimeSpan.FromMinutes(2));
            await Ban();

            ZoneCommand kick = Assert.Single(await _zoneOps.TakePendingCommands(_customer, 1));
            Assert.Contains("Spam", kick.Args);
        }

        [PostgresFact]
        public async Task ReplacementBan_DeliversOnlyNewKick()
        {
            await SeedOnlineCharacter();
            await Ban();
            await Ban("Replacement");

            ZoneCommand kick = Assert.Single(await _zoneOps.TakePendingCommands(_customer, 1));
            Assert.Contains("Replacement", kick.Args);
        }

        private async Task Ban(string reason = "Spam")
        {
            Assert.IsType<OkObjectResult>(await _controller.AddSanction(_user,
                new() { Kind = SanctionKinds.Ban, Reason = reason }));
        }

        private async Task SeedOnlineCharacter()
        {
            await using var connection = new NpgsqlConnection(_connectionString);
            await connection.ExecuteAsync(@"
                INSERT INTO Users (UserGUID, CustomerGUID, FirstName, LastName, Email, PasswordHash, Role)
                VALUES (@Player, @Customer, 'Test', 'Player', 'test@example.com', '', 'Player');
                INSERT INTO Maps (CustomerGUID, MapID, MapName, Width, Height, ZoneName)
                VALUES (@Customer, 1, 'TestMap', 1, 1, 'TestZone');
                INSERT INTO MapInstances (CustomerGUID, MapInstanceID, WorldServerID, MapID, Port, Status)
                VALUES (@Customer, 1, 1, 1, 7777, 2);
                WITH NewClass AS (
                    INSERT INTO Class (CustomerGUID, ClassName, StartingMapName, X, Y, Z)
                    VALUES (@Customer, 'TestClass', 'TestMap', 0, 0, 0) RETURNING ClassID),
                NewCharacter AS (
                    INSERT INTO Characters (CustomerGUID, UserGUID, CharName, X, Y, Z, ClassID)
                    SELECT @Customer, @Player, 'Ada', 0, 0, 0, ClassID FROM NewClass RETURNING CharacterID)
                INSERT INTO CharOnMapInstance (CustomerGUID, CharacterID, MapInstanceID)
                SELECT @Customer, CharacterID, 1 FROM NewCharacter", new { Customer = _customer, Player = _user });
        }
    }
}
