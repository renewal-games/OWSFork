using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using OWSData.Health;
using OWSShared;
using OWSShared.Middleware;
using OWSTests.CharacterPersistence;
using Xunit;

namespace OWSTests.Health
{
    /// <summary>
    /// A service started without a setting it can't work without must not answer Healthy.
    /// </summary>
    [Collection(ServiceHostEnvironmentCollection.Name)]
    public class RequiredSettingsHealthTests
    {
        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData(" ")]
        public async Task Postgres_Unhealthy_WithoutAConnectionString(string connectionString)
        {
            IConfiguration configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string> { ["OWSStorageConfig:OWSDBConnectionString"] = connectionString })
                .Build();
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddHealthChecks().AddOWSPostgres(configuration);
            await using ServiceProvider provider = services.BuildServiceProvider();

            HealthReport report = await provider.GetRequiredService<HealthCheckService>().CheckHealthAsync();

            Assert.Equal(HealthStatus.Unhealthy, report.Status);
            Assert.Contains("OWSDBConnectionString is not set", report.Entries["postgres"].Description);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        public async Task CharacterPersistence_Unhealthy_AndStillRejectsCallers_WithoutAServiceKey(string configuredKey)
        {
            await WithCharacterPersistence(configuredKey, isDevelopment: false, async client =>
            {
                using HttpResponseMessage health = await client.GetAsync("health");
                Assert.Equal(HttpStatusCode.ServiceUnavailable, health.StatusCode);

                client.DefaultRequestHeaders.Add("X-CustomerGUID", Guid.NewGuid().ToString());
                client.DefaultRequestHeaders.Add(SamsaraServiceKeyCheck.Header, TestServiceKey.Key);
                using HttpResponseMessage call = await client.PostAsJsonAsync("api/Characters/AddQuestListToDatabase", new { });
                Assert.Equal(HttpStatusCode.Unauthorized, call.StatusCode);
            });
        }

        [Theory]
        [InlineData(TestServiceKey.Key, false)]
        [InlineData(null, true)]
        public async Task CharacterPersistence_Healthy_WithAServiceKeyOrInDevelopment(string configuredKey, bool isDevelopment)
        {
            await WithCharacterPersistence(configuredKey, isDevelopment, async client =>
            {
                using HttpResponseMessage health = await client.GetAsync("health");
                Assert.Equal(HttpStatusCode.OK, health.StatusCode);
            });
        }

        // SamsaraServiceKeyCheck reads the key and the environment once per process, so the host gets its gate settings here.
        // The Postgres check is taken out, as if the database were healthy, so only the key decides.
        private static async Task WithCharacterPersistence(string configuredKey, bool isDevelopment, Func<HttpClient, Task> test)
        {
            var settings = new Dictionary<string, string>
            {
                ["OWSStorageConfig__OWSDBBackend"] = "postgres",
                ["OWSStorageConfig__OWSDBConnectionString"] = "Host=127.0.0.1;Port=1;Username=none;Password=none"
            };
            var previous = settings.Keys.ToDictionary(key => key, Environment.GetEnvironmentVariable);
            try
            {
                foreach (var (key, value) in settings)
                    Environment.SetEnvironmentVariable(key, value);

                await using WebApplicationFactory<OWSCharacterPersistence.Startup> factory = new WebApplicationFactory<OWSCharacterPersistence.Startup>()
                    .WithWebHostBuilder(web => web.ConfigureTestServices(services =>
                    {
                        services.AddSingleton(new ServiceKeyGateSettings { Required = true, ConfiguredKey = configuredKey, IsDevelopment = isDevelopment });
                        services.Configure<HealthCheckServiceOptions>(options =>
                            options.Registrations.Remove(options.Registrations.Single(check => check.Name == "postgres")));
                    }));
                using HttpClient client = factory.CreateClient();
                await test(client);
            }
            finally
            {
                foreach (var (key, value) in previous)
                    Environment.SetEnvironmentVariable(key, value);
            }
        }
    }
}
