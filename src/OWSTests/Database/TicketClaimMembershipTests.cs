using System;
using System.Linq;
using System.Threading.Tasks;
using Dapper;
using Npgsql;
using OWSData.Models.Composites;
using OWSData.Repositories.Implementations.Postgres;
using OWSShared.Options;
using Xunit;

namespace OWSTests.Database
{
    public class TicketClaimMembershipTests : IClassFixture<PostgresTestDatabases>
    {
        private const string Name = "Reconnect";
        private const int Instance = 1;
        private readonly Guid _customer = Guid.NewGuid();
        private readonly string _connectionString;
        private readonly CharactersRepository _characters;
        private readonly InstanceManagementRepository _instances;
        private readonly CharacterOwnersRepository _owners;
        private readonly JoinTicketsRepository _tickets;

        public TicketClaimMembershipTests(PostgresTestDatabases databases)
        {
            _connectionString = databases.ConnectionString(SchemaSource.Migrated);
            var options = Microsoft.Extensions.Options.Options.Create(new StorageOptions
            {
                OWSDBBackend = "postgres",
                OWSDBConnectionString = _connectionString
            });
            _characters = new CharactersRepository(options, Microsoft.Extensions.Logging.Abstractions.NullLogger<CharactersRepository>.Instance);
            _instances = new InstanceManagementRepository(options);
            _owners = new CharacterOwnersRepository(options);
            _tickets = new JoinTicketsRepository(options);
        }

        [PostgresFact]
        public async Task SameInstanceReconnect_RestoresReservationRemovedByLateLogout()
        {
            int characterID = await SeedCharacterAndInstance();
            await _characters.AddCharacterToMapInstanceByCharName(_customer, Name, Instance);
            var oldOwner = await _owners.ClaimByName(_customer, Name, Instance);
            Assert.True(oldOwner.Success);

            await _characters.AddCharacterToMapInstanceByCharName(_customer, Name, Instance);
            Guid ticket = await IssueTicket(characterID);
            Assert.Equal(new[] { Instance }, await Memberships());
            Assert.True(await _characters.PlayerLogout(_customer, Name, oldOwner.OwnerToken));
            Assert.Empty(await Memberships());

            Assert.True((await _tickets.RedeemTicket(_customer, ticket, Instance)).Success);
            var claim = await _owners.ClaimWithTicket(_customer, ticket, Instance);
            Assert.True(claim.Success);
            Assert.Equal(new[] { Instance }, await Memberships());

            Assert.True(await _characters.PlayerLogout(_customer, Name, claim.OwnerToken));
            Assert.Empty(await Memberships());
        }

        [PostgresFact]
        public async Task Cleanup_ProtectsLoadingPlayerFromIdleShutdown_UntilBothReservationAndAccessAreStale()
        {
            int characterID = await SeedCharacterAndInstance();
            await using var connection = new NpgsqlConnection(_connectionString);
            var player = new { CustomerGUID = _customer, CharacterID = characterID, UserGUID = Guid.NewGuid(), Instance };
            await connection.ExecuteAsync(@"
                INSERT INTO Users (UserGUID, CustomerGUID, FirstName, LastName, Email, PasswordHash, Role, LastAccess)
                VALUES (@UserGUID, @CustomerGUID, 'Test', 'Player', 'test@example.com', '', 'Player', NOW() - INTERVAL '10 minutes');
                UPDATE Characters SET UserGUID = @UserGUID WHERE CustomerGUID = @CustomerGUID AND CharacterID = @CharacterID;
                UPDATE Maps SET MinutesToShutdownAfterEmpty = 5 WHERE CustomerGUID = @CustomerGUID;
                UPDATE MapInstances SET LastUpdateFromServer = NOW(), NumberOfReportedPlayers = 0,
                    LastServerEmptyDate = NOW() - INTERVAL '10 minutes'
                WHERE CustomerGUID = @CustomerGUID AND MapInstanceID = @Instance", player);

            await _characters.AddCharacterToMapInstanceByCharName(_customer, Name, Instance);
            await _characters.CleanUpInstances(_customer);
            Assert.Equal(new[] { Instance }, await Memberships());
            Assert.False((await _instances.BeginZoneInstanceShutdown(_customer, Instance, onlyIfIdle: true)).Success);

            await connection.ExecuteAsync(@"
                UPDATE CharOnMapInstance SET ReservedAt = NOW() - INTERVAL '4 minutes' WHERE CustomerGUID = @CustomerGUID;
                UPDATE Users SET LastAccess = NOW() WHERE UserGUID = @UserGUID", player);
            await _characters.CleanUpInstances(_customer);
            Assert.Equal(new[] { Instance }, await Memberships());

            await connection.ExecuteAsync("UPDATE Users SET LastAccess = NOW() - INTERVAL '10 minutes' WHERE UserGUID = @UserGUID", player);
            await _characters.CleanUpInstances(_customer);
            Assert.Empty(await Memberships());
            Assert.True((await _instances.BeginZoneInstanceShutdown(_customer, Instance, onlyIfIdle: true)).Success);
        }

        [PostgresFact]
        public async Task Claim_RefreshesOnlyTheClaimedReservation()
        {
            int characterID = await SeedCharacterAndInstance();
            await _characters.AddCharacterToMapInstanceByCharName(_customer, Name, Instance);
            Guid ticket = await IssueTicket(characterID);
            await using var connection = new NpgsqlConnection(_connectionString);
            await connection.ExecuteAsync(@"INSERT INTO CharOnMapInstance (CustomerGUID, CharacterID, MapInstanceID)
                VALUES (@CustomerGUID, @CharacterID, 2);
                UPDATE CharOnMapInstance SET ReservedAt = NOW() - INTERVAL '10 minutes'
                WHERE CustomerGUID = @CustomerGUID", new { CustomerGUID = _customer, CharacterID = characterID });

            Assert.True((await _tickets.RedeemTicket(_customer, ticket, Instance)).Success);
            Assert.True((await _owners.ClaimWithTicket(_customer, ticket, Instance)).Success);
            Assert.Equal(new[] { Instance, 2 }, await Memberships());
            Assert.Equal(new[] { Instance }, (await connection.QueryAsync<int>(@"
                SELECT MapInstanceID FROM CharOnMapInstance
                WHERE CustomerGUID = @CustomerGUID AND ReservedAt > NOW() - INTERVAL '1 minute'",
                new { CustomerGUID = _customer })).ToArray());
        }

        [PostgresFact]
        public async Task Claim_AfterInstanceRemoval_SucceedsWithoutAddingMembership()
        {
            int characterID = await SeedCharacterAndInstance();
            Guid ticket = await IssueTicket(characterID);
            await using var connection = new NpgsqlConnection(_connectionString);
            await connection.ExecuteAsync("DELETE FROM MapInstances WHERE CustomerGUID = @CustomerGUID",
                new { CustomerGUID = _customer });

            Assert.True((await _tickets.RedeemTicket(_customer, ticket, Instance)).Success);
            Assert.True((await _owners.ClaimWithTicket(_customer, ticket, Instance)).Success);
            Assert.Empty(await Memberships());
        }

        [PostgresFact]
        public async Task Claim_UnredeemedTicket_IsRefusedWithoutAddingMembership()
        {
            Guid ticket = await IssueTicket(await SeedCharacterAndInstance());
            Assert.False((await _owners.ClaimWithTicket(_customer, ticket, Instance)).Success);
            Assert.Empty(await Memberships());
        }

        private Task<Guid> IssueTicket(int characterID) =>
            _tickets.IssueTicket(_customer, Guid.NewGuid(), Guid.NewGuid(), characterID, Name, Instance,
                new JoinTicketStart { Mode = JoinTicketStartMode.StoredPosition });

        private async Task<int[]> Memberships()
        {
            await using var connection = new NpgsqlConnection(_connectionString);
            return (await connection.QueryAsync<int>(
                "SELECT MapInstanceID FROM CharOnMapInstance WHERE CustomerGUID = @CustomerGUID ORDER BY MapInstanceID",
                new { CustomerGUID = _customer })).ToArray();
        }

        private async Task<int> SeedCharacterAndInstance()
        {
            await using var connection = new NpgsqlConnection(_connectionString);
            return await connection.QuerySingleAsync<int>(@"
                INSERT INTO Maps (CustomerGUID, MapID, MapName, Width, Height, ZoneName)
                VALUES (@CustomerGUID, 1, 'TestMap', 1, 1, 'TestZone');
                INSERT INTO MapInstances (CustomerGUID, MapInstanceID, WorldServerID, MapID, Port, Status)
                VALUES (@CustomerGUID, @Instance, 1, 1, 7777, 2), (@CustomerGUID, 2, 1, 1, 7778, 2);
                WITH NewClass AS (
                    INSERT INTO Class (CustomerGUID, ClassName, StartingMapName, X, Y, Z)
                    VALUES (@CustomerGUID, 'TestClass', 'TestMap', 0, 0, 0) RETURNING ClassID)
                INSERT INTO Characters (CustomerGUID, CharName, X, Y, Z, ClassID)
                SELECT @CustomerGUID, @Name, 0, 0, 0, ClassID FROM NewClass RETURNING CharacterID",
                new { CustomerGUID = _customer, Instance, Name });
        }
    }
}
