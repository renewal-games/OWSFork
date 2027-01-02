using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using OWSShared.Messages;
using Xunit;

namespace OWSTests.InstanceLauncher
{
    public class RabbitMQDeploymentTests
    {
        private static string Repo(string path)
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory != null && !File.Exists(Path.Combine(directory.FullName, "src", "OWS.sln")))
                directory = directory.Parent;
            Assert.NotNull(directory);
            return File.ReadAllText(Path.Combine(directory.FullName, path));
        }

        private static string Source(string path) => Repo(Path.Combine("src", path));

        //RabbitMQ keys its database by node name, which defaults to the container hostname. Without a fixed one a
        //recreated container opens an empty database and leaves the durable launcher queues behind.
        [Theory]
        [InlineData(".docker/messaging.yml", "hostname: 'ows2'")]
        [InlineData("docker-compose.hetzner-dev.yml", "hostname: \"${RABBITMQ_NODE_HOSTNAME:?")]
        public void BrokerHostnameIsFixedSoRecreationKeepsTheDatabase(string path, string expected)
        {
            Assert.Contains(expected, Source(path));
        }

        [Fact]
        public void HetznerExampleNamesANodeHostnameForNewVolumes()
        {
            Assert.Matches(@"(?m)^RABBITMQ_NODE_HOSTNAME=\S+", Source(".env.hetzner-dev.example"));
        }

        [Fact]
        public void LocalCredentialOverlayIsGitignored()
        {
            Assert.Matches(@"(?m)^src/\.env\.rabbitmq\.local\s*$", Repo(".gitignore"));
        }

        //Every service image is built from src/, so an ignored-by-git env file would still be sent to the builder.
        [Theory]
        [InlineData(@"\.env\.rabbitmq\.local")]
        [InlineData(@"\.env\.hetzner-dev")]
        public void PrivateEnvFilesStayOutOfTheImageBuildContext(string file)
        {
            Assert.Matches(@"(?m)^\*\*/" + file + @"\s*$", Source(".dockerignore"));
        }

        [Fact]
        public void LiteHarnessWrapperKeepsThePasswordOffTheCommandLine()
        {
            string script = Repo(Path.Combine("scripts", "empty-zone-shutdown", "Invoke-LiteHarness.ps1"));
            Assert.DoesNotContain("--rabbit-password", script);
            Assert.DoesNotContain("--rabbit-user", script);
            Assert.Contains("$env:RABBITMQ_DEFAULT_PASS = $RabbitPassword", script);
        }

        [Theory]
        [InlineData(".docker/messaging.yml")]
        [InlineData("docker-compose.hetzner-dev.yml")]
        public void BrokerPortsAreLoopbackAndBootstrapCredentialsAreRequired(string path)
        {
            string compose = Source(path);
            foreach (string port in new[] { "5672", "15672" })
            {
                string[] bindings = compose.Split('\n').Where(line => line.TrimEnd().EndsWith(":" + port + "\"", StringComparison.Ordinal)).ToArray();
                Assert.Single(bindings);
                Assert.Contains("\"127.0.0.1:", bindings[0]);
            }
            Assert.Contains("RABBITMQ_DEFAULT_USER: \"${RABBITMQ_DEFAULT_USER:?", compose);
            Assert.Contains("RABBITMQ_DEFAULT_PASS: \"${RABBITMQ_DEFAULT_PASS:?", compose);
        }

        [Fact]
        public void ApplicationUserHasNoManagementTagsAndOnlyLauncherResourcePermissions()
        {
            string config = Source(".docker/rabbitmq/rabbitmq.conf");
            Assert.DoesNotMatch(@"(?m)^default_(user|pass)\s*=", config);
            Assert.Contains("default_user_tags.administrator = false", config);
            Assert.Contains("default_user_tags.management = false", config);
            foreach (string permission in new[] { "configure", "read", "write" })
            {
                string pattern = Regex.Match(config, @"(?m)^default_permissions\." + permission + @"\s*=\s*(.+)$").Groups[1].Value.Trim();
                Assert.NotEmpty(pattern);
                foreach (string exchange in new[] { LauncherCommandChannel.SpinUpExchange, LauncherCommandChannel.ShutDownExchange })
                {
                    Assert.Matches(pattern, exchange);
                    Assert.Matches(pattern, LauncherCommandChannel.QueueName(exchange, 42));
                }
                foreach (string unrelated in new[] { "unrelated", "amq.default", "ows.serverspinup.evil", "xows.serverspinup", "owsXserverspinup", "ows.serverspinup.42.launcher.extra" })
                    Assert.DoesNotMatch(pattern, unrelated);
            }
        }

        [Theory]
        [InlineData("OWSCharacterPersistence")]
        [InlineData("OWSGlobalData")]
        [InlineData("OWSInstanceManagement")]
        [InlineData("OWSInstanceLauncher")]
        public void HostSettingsHaveNoCommittedBrokerCredentials(string service)
        {
            using var json = JsonDocument.Parse(Source(service + "/appsettings.json"));
            var options = json.RootElement.GetProperty("RabbitMQOptions");
            Assert.Equal("", options.GetProperty("RabbitMQUserName").GetString());
            Assert.Equal("", options.GetProperty("RabbitMQPassword").GetString());
            Assert.Equal("127.0.0.1", options.GetProperty("RabbitMQHostName").GetString());
        }

        [Fact]
        public void ContainerClientsUseComposeDnsAndTheBootstrapCredentials()
        {
            Assert.Contains("RabbitMQHostName=\"messaging\"", Source(".env"));
            string compose = Source("docker-compose.yml");
            Assert.DoesNotContain("${RabbitMQUserName}", compose);
            Assert.DoesNotContain("${RabbitMQPassword}", compose);
            Assert.Equal(3, Regex.Matches(compose, @"RabbitMQOptions__RabbitMQPassword=\$\{RABBITMQ_DEFAULT_PASS:\?").Count);
        }
    }
}
