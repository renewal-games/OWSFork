using System;
using System.Threading.Tasks;
using Dapper;
using Grpc.Core;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using OWSData.Models.StoredProcs;
using OWSData.Repositories.Implementations.Postgres;
using OWSData.Repositories.Interfaces;
using OWSParty.Service;
using OWSShared.Implementations;
using OWSShared.Options;
using OWSTests.Database;
using OWSTests.Grpc;
using PartyServiceApp.Protos;
using Xunit;

namespace OWSTests.Party
{
    [Collection(SessionAuthEnvironmentCollection.Name)]
    public class PartySessionAuthDatabaseTests : IClassFixture<PostgresTestDatabases>
    {
        private readonly PostgresTestDatabases _databases;

        public PartySessionAuthDatabaseTests(PostgresTestDatabases databases) => _databases = databases;

        [PostgresTheory]
        [InlineData(PartyAction.MessageTypeKick, "Leader", "Only the party leader can remove other members.")]
        [InlineData(PartyAction.MessageTypeDismiss, null, "Only the party leader can disband the party.")]
        [InlineData(PartyAction.MessageTypeMakeLead, "Target", "Only the party leader can change party leader.")]
        public async Task MemberSession_ConflictingActorGuid_DoesNotGrantLeadership(PartyAction action, string targetName, string expectedError)
        {
            Guid customer = Guid.NewGuid();
            Guid session = Guid.NewGuid();
            string connectionString = _databases.ConnectionString(SchemaSource.Migrated);
            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.ExecuteAsync(@"WITH PartyClass AS (
                        INSERT INTO Class (CustomerGUID, ClassName, StartingMapName, X, Y, Z)
                        VALUES (@Customer, 'PartyClass', 'TestMap', 0, 0, 0) RETURNING ClassID
                    )
                    INSERT INTO Characters (CustomerGUID, CharGuid, CharName, ClassID, X, Y, Z)
                    SELECT @Customer, gen_random_uuid(), Members.CharName, PartyClass.ClassID, 0, 0, 0
                    FROM PartyClass CROSS JOIN (VALUES ('Leader'), ('Member'), ('Target')) AS Members(CharName)",
                    new { Customer = customer });
            }

            var characters = new CharactersRepository(Microsoft.Extensions.Options.Options.Create(new StorageOptions
            {
                OWSDBBackend = "postgres",
                OWSDBConnectionString = connectionString
            }), NullLogger<CharactersRepository>.Instance);
            PartyToSend roster = await characters.CreatePartyOrAddMember(customer, new PartyToSend
            {
                PartyAction = PartyAction.MessageTypeCreate,
                PartyInfo = new PartyInfo(),
                PartyMembers =
                {
                    new PartyMemberInfo { CharName = "Leader", PartyLeader = true },
                    new PartyMemberInfo { CharName = "Member" },
                    new PartyMemberInfo { CharName = "Target" }
                }
            });
            PartyMemberInfo leader = Assert.Single(roster.PartyMembers, member => member.PartyLeader);
            Assert.True(Guid.TryParse(leader.CharGuid, out _));
            var request = new PartyToSend
            {
                CustomerGuid = customer.ToString(),
                PartyAction = action,
                PartyInfo = new PartyInfo { PartyGuid = roster.PartyInfo.PartyGuid },
                // The session gate accepts this spelling of Member. The repository needs the canonical name.
                PartyMembers = { new PartyMemberInfo { CharName = " member ", CharGuid = leader.CharGuid, PartyLeader = true } }
            };
            if (targetName != null)
            {
                request.PartyMembers.Add(new PartyMemberInfo { CharName = targetName });
            }

            IUsersRepository users = FakeRepository.Create<IUsersRepository>((method, args) =>
            {
                Assert.Equal(nameof(IUsersRepository.GetUserSession), method.Name);
                Assert.Equal(customer, (Guid)args[0]);
                Assert.Equal(session, (Guid)args[1]);
                return Task.FromResult(new GetUserSession { UserGuid = Guid.NewGuid(), SelectedCharacterName = "Member" });
            });
            var service = new PartyService(characters, users, new HeaderCustomerGUID(), NullLogger<PartyService>.Instance);
            using var flag = new PartySessionAuthTests.SessionAuthFlag(true);

            var error = await Assert.ThrowsAsync<RpcException>(() => service.SendPartyMsg(request,
                PartySessionAuthTests.SessionContext(session, customer)));

            Assert.Equal(StatusCode.InvalidArgument, error.StatusCode);
            Assert.Equal(expectedError, error.Status.Detail);
            Assert.Equal(roster.PartyMembers, (await characters.GetInitialPartySettings(customer, "Member")).PartyMembers);
        }
    }
}
