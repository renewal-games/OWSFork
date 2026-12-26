using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Dapper;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using OWSData.Models.StoredProcs;
using OWSData.Repositories.Implementations.Postgres;
using OWSData.Repositories.Interfaces;
using OWSPublicAPI.DTOs;
using OWSPublicAPI.Requests.Users;
using OWSPublicAPI.Services;
using OWSShared.Implementations;
using OWSShared.Options;
using OWSTests.PublicAPI;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Exceptions;
using Serilog.Formatting.Compact;
using Xunit;

namespace OWSTests.Database
{
    // The login handler writes to the process-wide Serilog logger.
    [CollectionDefinition(nameof(LoginFailureLogTests), DisableParallelization = true)]
    public class LoginLogCollection { }

    [Collection(nameof(LoginFailureLogTests))]
    public class LoginFailureLogTests : IClassFixture<PostgresTestDatabases>
    {
        private const string Email = "login-marker@example.com";
        private const string Password = "password-marker-492";
        private readonly PostgresTestDatabases _databases;
        private readonly HeaderCustomerGUID _customer = new() { CustomerGUID = Guid.NewGuid() };

        public LoginFailureLogTests(PostgresTestDatabases databases) => _databases = databases;

        [PostgresFact]
        public async Task PasswordLogin_LogsSqlStateWithoutCredentials()
        {
            var users = await UsersWithMissingTable("DROP TABLE LoginFailures");
            var (audit, fake) = Fake<IAuditRepository>.Create();
            fake.Handlers["Add"] = _ => Task.CompletedTask;
            var request = new LoginAndCreateSessionRequest { Email = Email, Password = Password };
            request.SetData(users, _customer, audit, null);

            var sink = new ErrorLog();
            using var logger = sink.CreateLogger();
            var previous = Log.Logger;
            try
            {
                Log.Logger = logger;
                var result = Assert.IsType<OkObjectResult>(await request.Handle());
                Assert.Equal("Login service unavailable", Assert.IsType<PlayerLoginAndCreateSession>(result.Value).ErrorMessage);
            }
            finally
            {
                Log.Logger = previous;
            }

            sink.AssertSafe();
        }

        [PostgresTheory]
        [InlineData("DROP TABLE LoginFailures", "loginfailures")]
        [InlineData("ALTER TABLE Users RENAME TO MissingUsers", "users")]
        public async Task Registration_EscapingDatabaseErrorDoesNotExposeCredentials(string sql, string table)
        {
            var users = await UsersWithMissingTable(sql);
            var (settings, fake) = Fake<IConsoleSettingsRepository>.Create();
            fake.Handlers["GetAll"] = _ => Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>());
            var dto = new RegisterUserDTO { Email = Email, Password = Password, FirstName = "Test", LastName = "Player" };
            var request = new RegisterUserRequest(dto, users, null, _customer, new LoginGate(null, settings, users),
                new DefaultPublicAPIInputValidation(), NullLogger.Instance);

            var error = await Assert.ThrowsAsync<PostgresException>(request.Handle);
            Assert.Contains(table, error.MessageText);
            var sink = new ErrorLog();
            using var logger = sink.CreateLogger();
            logger.Error(error, "Unhandled registration error");
            sink.AssertSafe();
            Assert.Null(error.BatchCommand);
        }

        private async Task<UsersRepository> UsersWithMissingTable(string sql)
        {
            string connectionString = await _databases.CreateDatabaseAsync(SchemaSource.SetupSql);
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.ExecuteAsync(sql);
            var storage = Microsoft.Extensions.Options.Options.Create(new StorageOptions { OWSDBConnectionString = connectionString });
            return new UsersRepository(storage, NullLogger<UsersRepository>.Instance);
        }

        private sealed class ErrorLog : ILogEventSink
        {
            private readonly StringWriter _output = new();

            public Logger CreateLogger() => new LoggerConfiguration()
                .MinimumLevel.Error().Enrich.WithExceptionDetails().WriteTo.Sink(this).CreateLogger();

            public void Emit(LogEvent logEvent) => new RenderedCompactJsonFormatter().Format(logEvent, _output);

            public void AssertSafe()
            {
                string line = _output.ToString();
                Assert.Contains(PostgresErrorCodes.UndefinedTable, line);
                Assert.DoesNotContain(Password, line);
                Assert.DoesNotContain(Email, line);
            }
        }
    }
}
