using System;
using System.Threading.Tasks;
using Dapper;
using Npgsql;
using OWSData.Models.Composites;
using OWSData.Repositories.Implementations.Postgres;
using OWSShared.Options;
using Xunit;

namespace OWSTests.Database
{
    /// <summary>UpdateUser succeeds only when it found the user, within the customer, to update.</summary>
    public class UpdateUserTests : IClassFixture<PostgresTestDatabases>
    {
        private readonly PostgresTestDatabases _databases;

        public UpdateUserTests(PostgresTestDatabases databases)
        {
            _databases = databases;
        }

        [PostgresTheory]
        [InlineData(SchemaSource.SetupSql)]
        [InlineData(SchemaSource.Migrated)]
        public async Task ExistingUser_IsUpdated_AndSavingTheSameValuesAgainSucceeds(SchemaSource source)
        {
            UsersRepository users = Repository(source);
            var (customerGUID, userGUID) = await RegisteredUser(source, users);

            for (int i = 0; i < 2; i++)
            {
                SuccessAndErrorMessage result = await users.UpdateUser(customerGUID, userGUID, "New", "Name", "new@example.com");

                Assert.True(result.Success, result.ErrorMessage);
                Assert.Equal("New Name new@example.com", await Stored(source, userGUID));
            }
        }

        [PostgresTheory]
        [InlineData(SchemaSource.SetupSql)]
        [InlineData(SchemaSource.Migrated)]
        public async Task UnknownUser_OrAnotherCustomersUser_IsNotFound(SchemaSource source)
        {
            UsersRepository users = Repository(source);
            var (customerGUID, userGUID) = await RegisteredUser(source, users);

            SuccessAndErrorMessage unknown = await users.UpdateUser(customerGUID, Guid.NewGuid(), "New", "Name", "new@example.com");
            SuccessAndErrorMessage otherCustomer = await users.UpdateUser(Guid.NewGuid(), userGUID, "New", "Name", "new@example.com");

            Assert.False(unknown.Success);
            Assert.Equal("User not found.", unknown.ErrorMessage);
            Assert.False(otherCustomer.Success);
            Assert.Equal("User not found.", otherCustomer.ErrorMessage);
            Assert.Equal("Test User old@example.com", await Stored(source, userGUID));
        }

        private UsersRepository Repository(SchemaSource source) =>
            new(Microsoft.Extensions.Options.Options.Create(new StorageOptions { OWSDBBackend = "postgres", OWSDBConnectionString = _databases.ConnectionString(source) }),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<UsersRepository>.Instance);

        private async Task<(Guid CustomerGUID, Guid UserGUID)> RegisteredUser(SchemaSource source, UsersRepository users)
        {
            Guid customerGUID = Guid.NewGuid();
            Assert.True((await users.RegisterUser(customerGUID, "old@example.com", "pw", "Test", "User")).Success);

            await using var connection = new NpgsqlConnection(_databases.ConnectionString(source));
            return (customerGUID, await connection.ExecuteScalarAsync<Guid>(
                "SELECT UserGUID FROM Users WHERE CustomerGUID = @CustomerGUID", new { CustomerGUID = customerGUID }));
        }

        private async Task<string> Stored(SchemaSource source, Guid userGUID)
        {
            await using var connection = new NpgsqlConnection(_databases.ConnectionString(source));
            return await connection.ExecuteScalarAsync<string>(
                "SELECT FirstName || ' ' || LastName || ' ' || Email FROM Users WHERE UserGUID = @UserGUID", new { UserGUID = userGUID });
        }
    }
}
