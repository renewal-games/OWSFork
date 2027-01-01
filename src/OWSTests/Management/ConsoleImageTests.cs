using System;
using System.IO;
using System.Linq;
using OWSTests.Database;
using Xunit;

namespace OWSTests.Management
{
    public class ConsoleImageTests
    {
        private static readonly string Src = Path.Combine(PostgresTestDatabases.FindRepoRoot(), "src");

        [Fact]
        public void FinalImageStoresTheBuildCommit()
        {
            string[] lines = File.ReadAllLines(Path.Combine(Src, "OWSManagement", "Dockerfile"));
            int finalStage = Array.FindLastIndex(lines, line => line.StartsWith("FROM "));
            var instructions = lines.Skip(finalStage).Select(line => line.Trim());

            Assert.Contains("ENV OWS_GIT_COMMIT=$OWS_GIT_COMMIT",
                instructions.SkipWhile(line => line != "ARG OWS_GIT_COMMIT="));
        }

        [Fact]
        public void HetznerComposePassesTheCommitOnlyAtBuildTime()
        {
            string[] lines = File.ReadAllLines(Path.Combine(Src, "docker-compose.hetzner-dev.yml"));
            var service = lines.SkipWhile(line => line != "  owsmanagement:").Skip(1)
                .TakeWhile(line => string.IsNullOrWhiteSpace(line) || line.StartsWith("    ")).ToArray();

            // A runtime override would relabel an existing image after a git pull.
            string commit = Assert.Single(service, line => line.TrimStart().StartsWith("OWS_GIT_COMMIT:"));
            var build = service.SkipWhile(line => line != "    build:").Skip(1)
                .TakeWhile(line => line.StartsWith("      "));
            Assert.Contains(commit, build.SkipWhile(line => line != "      args:"));
            Assert.Equal("OWS_GIT_COMMIT: \"${OWS_GIT_COMMIT:-}\"", commit.Trim());
        }
    }
}
