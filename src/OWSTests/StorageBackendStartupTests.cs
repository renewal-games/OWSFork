extern alias ActionHouse;

using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using OWSShared.Middleware;
using Xunit;

namespace OWSTests
{
    [CollectionDefinition(nameof(StorageBackendStartupTests), DisableParallelization = true)]
    [Collection(nameof(StorageBackendStartupTests))]
    public class StorageBackendStartupTests
    {
        public static TheoryData<string, string> Backends => new()
        {
            { null, "missing" },
            { "", "empty" },
            { "Postgres", "unsupported value 'Postgres'" },
            { "mysql", "unsupported value 'mysql'" },
            { "postgres", null }
        };

        [Theory, MemberData(nameof(Backends))]
        public void ActionHouseRequiresPostgres(string backend, string error) =>
            CheckStartup<ActionHouse::OWSActionHouse.Pages.IndexModel>(backend, error);

        [Theory, MemberData(nameof(Backends))]
        public void CharacterPersistenceRequiresPostgres(string backend, string error) =>
            CheckStartup<OWSCharacterPersistence.Startup>(backend, error);

        [Theory, MemberData(nameof(Backends))]
        public void ChatRequiresPostgres(string backend, string error) =>
            CheckStartup<OWSChat.Service.ChatService>(backend, error);

        [Theory, MemberData(nameof(Backends))]
        public void GlobalDataRequiresPostgres(string backend, string error) =>
            CheckStartup<OWSGlobalData.Startup>(backend, error);

        [Theory, MemberData(nameof(Backends))]
        public void GuildRequiresPostgres(string backend, string error) =>
            CheckStartup<OWSGuild.Service.GuildService>(backend, error);

        [Theory, MemberData(nameof(Backends))]
        public void InstanceManagementRequiresPostgres(string backend, string error) =>
            CheckStartup<OWSInstanceManagement.Startup>(backend, error);

        [Theory, MemberData(nameof(Backends))]
        public void ManagementRequiresPostgres(string backend, string error) =>
            CheckStartup<OWSManagement.Startup>(backend, error);

        [Theory, MemberData(nameof(Backends))]
        public void PartyRequiresPostgres(string backend, string error) =>
            CheckStartup<OWSParty.Service.PartyService>(backend, error);

        [Theory, MemberData(nameof(Backends))]
        public void PublicApiRequiresPostgres(string backend, string error) =>
            CheckStartup<OWSPublicAPI.Startup>(backend, error);

        private static void CheckStartup<T>(string backend, string expectedError) where T : class
        {
            // Leave the whole section absent for the missing case. Keep workers off any real database.
            var settings = new Dictionary<string, string>
            {
                ["OWSStorageConfig__OWSDBBackend"] = backend,
                ["OWSStorageConfig__OWSDBConnectionString"] = backend == null ? null : "Host=127.0.0.1;Port=1;Username=none;Password=none",
                ["RabbitMQOptions__RabbitMQHostName"] = "localhost",
                ["RabbitMQOptions__RabbitMQUserName"] = "guest",
                ["RabbitMQOptions__RabbitMQPassword"] = "guest"
            };
            var previous = settings.Keys.ToDictionary(key => key, Environment.GetEnvironmentVariable);
            string[] anonymous = StoreCustomerGUIDMiddleware.AnonymousPathPrefixes;
            string[] protectedPaths = StoreCustomerGUIDMiddleware.ProtectedPathPrefixes;
            try
            {
                foreach (var (key, value) in settings)
                    Environment.SetEnvironmentVariable(key, value);

                // Use the test appsettings.json, which has no storage section, for minimal hosts too.
                using var factory = new WebApplicationFactory<T>()
                    .WithWebHostBuilder(web => web.UseContentRoot(AppContext.BaseDirectory));
                if (expectedError == null)
                {
                    Assert.NotNull(factory.Server);
                    return;
                }

                var error = Assert.Throws<InvalidOperationException>(() => factory.Server);
                Assert.Contains("OWSStorageConfig:OWSDBBackend", error.Message);
                Assert.Contains(expectedError, error.Message);
            }
            finally
            {
                foreach (var (key, value) in previous)
                    Environment.SetEnvironmentVariable(key, value);
                StoreCustomerGUIDMiddleware.AnonymousPathPrefixes = anonymous;
                StoreCustomerGUIDMiddleware.ProtectedPathPrefixes = protectedPaths;
            }
        }
    }
}
