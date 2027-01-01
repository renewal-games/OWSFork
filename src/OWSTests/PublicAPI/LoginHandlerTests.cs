using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using OWSData.Models.Composites;
using OWSData.Models.StoredProcs;
using OWSData.Repositories.Interfaces;
using OWSPublicAPI.DTOs;
using OWSPublicAPI.Requests.Users;
using OWSPublicAPI.Services;
using OWSShared.Interfaces;
using OWSTests.Grpc;
using Serilog.Events;
using Xunit;

namespace OWSTests.PublicAPI
{
    /// <summary>
    /// The password and Steam login handlers, through LoginGate.AdmitNewSession: a login that LoginGate refuses (ban,
    /// maintenance) logs out the session the login SQL created and leaves the account's earlier sessions alone; an
    /// admitted one ends the earlier sessions; a database error answers "Login service unavailable" instead of throwing.
    /// Database behaviour is in OWSTests.Database.LoginSessionReplaceTests.
    /// </summary>
    [Collection(SessionAuthEnvironmentCollection.Name)]
    public class LoginHandlerTests
    {
        private static readonly Guid SessionGUID = new("00112233-4455-6677-8899-aabbccddeeff");
        private static readonly Guid UserGUID = Guid.NewGuid();

        [Theory]
        [InlineData(255, 100)]
        [InlineData(20, 1024)]
        public async Task PasswordLogin_AllowsTrimmedEmailAndLegacyPasswords(int emailLength, int passwordLength)
        {
            var env = new Env(banned: false);
            string email = new string('a', emailLength - 12) + "@example.com";
            string password = new string('p', passwordLength);

            Assert.True((await env.Password(" " + email + " ", password)).Authenticated);

            var call = Assert.Single(env.Users.Calls, c => c.Method == "LoginAndCreateSession");
            Assert.Equal(email, call.Args[1]);
            Assert.Equal(password, call.Args[2]);
        }

        [Fact]
        public async Task PasswordLogin_TrimsOnlySpaces_LikeTheLoginSql()
        {
            var env = new Env(banned: false);

            await env.Password(" player@example.com\t ");

            var call = Assert.Single(env.Users.Calls, c => c.Method == "LoginAndCreateSession");
            Assert.Equal("player@example.com\t", call.Args[1]);
        }

        [Theory]
        [InlineData(256, 10)]
        [InlineData(20, 1025)]
        public async Task PasswordLogin_RefusesOversizedCredentialsBeforeDatabase(int emailLength, int passwordLength)
        {
            var env = new Env(banned: false);
            string email = new string('a', emailLength - 12) + "@example.com";
            string password = new string('p', passwordLength);
            using var log = new RejectionLog();

            var result = await env.Password(email, password);

            Assert.False(result.Authenticated);
            Assert.Null(result.UserSessionGuid);
            Assert.Equal("Invalid email or password", result.ErrorMessage);
            Assert.Empty(env.Users.Calls);
            Assert.Empty(env.Audit.Calls);
            LogEvent logged = Assert.Single(log.Events);
            Assert.Equal("oversized", RejectionLog.Property(logged, "Result"));
            Assert.DoesNotContain(email, logged.RenderMessage());
            Assert.DoesNotContain(password, logged.RenderMessage());
        }

        [Fact]
        public async Task PasswordLogin_Banned_LogsOutTheNewSession_KeepsEarlierOnes()
        {
            var env = new Env(banned: true);

            PlayerLoginAndCreateSession result = await env.Password();

            Assert.False(result.Authenticated);
            Assert.Equal(Guid.Empty, result.UserSessionGuid);
            Assert.Equal(new[] { SessionGUID }, env.LoggedOutSessions());
            Assert.Empty(env.EndedEarlierThan());
        }

        [Fact]
        public async Task PasswordLogin_Maintenance_LogsOutTheNewSession_KeepsEarlierOnes()
        {
            var env = new Env(banned: false, loginsOpen: false);

            PlayerLoginAndCreateSession result = await env.Password();

            Assert.False(result.Authenticated);
            Assert.Equal(LoginGate.MaintenanceMessage, result.ErrorMessage);
            Assert.Equal(new[] { SessionGUID }, env.LoggedOutSessions());
            Assert.Empty(env.EndedEarlierThan());
        }

        [Fact]
        public async Task SteamLogin_Banned_LogsOutTheNewSession_KeepsEarlierOnes()
        {
            var env = new Env(banned: true);

            PlayerLoginAndCreateSession result = await env.Steam();

            Assert.False(result.Authenticated);
            Assert.Equal(Guid.Empty, result.UserSessionGuid);
            Assert.Equal(new[] { SessionGUID }, env.LoggedOutSessions());
            Assert.Empty(env.EndedEarlierThan());
        }

        [Fact]
        public async Task AllowedLogins_KeepTheSession_EndEarlierOnes()
        {
            var env = new Env(banned: false);

            Assert.Equal(SessionGUID, (await env.Password()).UserSessionGuid);
            Assert.Equal(SessionGUID, (await env.Steam()).UserSessionGuid);
            Assert.Empty(env.LoggedOutSessions());
            Assert.Equal(new[] { SessionGUID, SessionGUID }, env.EndedEarlierThan());
        }

        [Fact]
        public async Task SuccessfulLoginsAndLogout_LogOnlyTheSessionTag()
        {
            var env = new Env(banned: false);
            using var log = new RejectionLog();

            Assert.True((await env.Password()).Authenticated);
            Assert.True((await env.Steam()).Authenticated);
            Assert.True((await env.Logout()).Success);

            Assert.Collection(log.Events,
                e => Assert.Equal("password", RejectionLog.Property(e, "Method")),
                e => Assert.Equal("steam", RejectionLog.Property(e, "Method")),
                e => Assert.StartsWith("user_logout", e.MessageTemplate.Text));
            Assert.All(log.Events, e => AssertSessionTag(e, "e34f7b59"));
        }

        private static void AssertSessionTag(LogEvent logEvent, string expected)
        {
            string message = logEvent.RenderMessage();
            Assert.DoesNotContain(SessionGUID.ToString(), message, StringComparison.OrdinalIgnoreCase);
            Assert.All(logEvent.Properties.Values, value =>
                Assert.DoesNotContain(SessionGUID.ToString(), value.ToString(), StringComparison.OrdinalIgnoreCase));
            Assert.Equal(expected, RejectionLog.Property(logEvent, "Session"));
            Assert.Contains(expected, message);
        }

        [Fact]
        public async Task SessionAlreadyEndedByANewerLogin_RefusesAsReplaced_DoesNotReportTheDeadSession()
        {
            // A newer login on the account was admitted first and its EndEarlierSessions deleted this session.
            var env = new Env(banned: false, sessionResolves: false, keptSessionLive: false);

            PlayerLoginAndCreateSession password = await env.Password();
            PlayerLoginAndCreateSession steam = await env.Steam();

            foreach (PlayerLoginAndCreateSession result in new[] { password, steam })
            {
                Assert.False(result.Authenticated);
                Assert.Equal(Guid.Empty, result.UserSessionGuid);
                Assert.Equal(LoginGate.ReplacedMessage, result.ErrorMessage);
            }
            Assert.Empty(env.EndedEarlierThan());
        }

        [Fact]
        public async Task SessionEndedByANewerLoginWhileAdmitting_RefusesAsReplaced()
        {
            // The session resolves when the gate reads it, then a newer login ends it before this one's EndEarlierSessions,
            // which finds it gone and ends nothing.
            var env = new Env(banned: false, keptSessionLive: false);

            PlayerLoginAndCreateSession result = await env.Password();

            Assert.False(result.Authenticated);
            Assert.Equal(Guid.Empty, result.UserSessionGuid);
            Assert.Equal(LoginGate.ReplacedMessage, result.ErrorMessage);
            Assert.Equal(new[] { SessionGUID }, env.EndedEarlierThan());
        }

        [Fact]
        public async Task ReadFailingAfterEarlierSessionsEnded_StillAdmits_KeepsTheNewSession()
        {
            // Once EndEarlierSessions commits, the account's earlier sessions are gone. A database read failing after
            // that must not refuse the login as unavailable and log out the only session the account has left.
            var env = new Env(banned: false, readsFailAfterEnding: true);

            PlayerLoginAndCreateSession result = await env.Password();

            Assert.True(result.Authenticated, result.ErrorMessage);
            Assert.Equal(SessionGUID, result.UserSessionGuid);
            Assert.Empty(env.LoggedOutSessions());
            Assert.Equal(new[] { SessionGUID }, env.EndedEarlierThan());
        }

        [Fact]
        public async Task EndingEarlierSessionsFails_RefusesAsUnavailable_LogsOutTheNewSession()
        {
            var env = new Env(banned: false, endEarlierThrows: true);
            using var log = new RejectionLog();

            PlayerLoginAndCreateSession password = await env.Password();
            PlayerLoginAndCreateSession steam = await env.Steam();

            foreach (PlayerLoginAndCreateSession result in new[] { password, steam })
            {
                Assert.False(result.Authenticated);
                Assert.Equal(Guid.Empty, result.UserSessionGuid);
                Assert.Equal(LoginGate.UnavailableMessage, result.ErrorMessage);
            }
            Assert.Equal(new[] { SessionGUID, SessionGUID }, env.LoggedOutSessions());
            Assert.Collection(log.Events,
                error => AssertSessionTag(error, "e34f7b59"),
                refusal => AssertSessionTag(refusal, "none"),
                error => AssertSessionTag(error, "e34f7b59"),
                refusal => AssertSessionTag(refusal, "none"));
        }

        [Fact]
        public async Task PasswordLogin_DatabaseError_AnswersUnavailable()
        {
            var env = new Env(banned: false, loginThrows: true);

            PlayerLoginAndCreateSession result = await env.Password();

            Assert.False(result.Authenticated);
            Assert.Equal(LoginGate.UnavailableMessage, result.ErrorMessage);
            Assert.Empty(env.EndedEarlierThan());
        }

        [Fact]
        public async Task SteamLogin_DatabaseError_AnswersUnavailable()
        {
            var env = new Env(banned: false, loginThrows: true);

            PlayerLoginAndCreateSession result = await env.Steam();

            Assert.False(result.Authenticated);
            Assert.Equal(Guid.Empty, result.UserSessionGuid);
            Assert.Equal(LoginGate.UnavailableMessage, result.ErrorMessage);
            Assert.Empty(env.EndedEarlierThan());
        }

        private sealed class Env
        {
            private readonly Fake<IUsersRepository> _users;
            public Fake<IUsersRepository> Users => _users;
            public Fake<IAuditRepository> Audit { get; }
            private readonly IUsersRepository _usersProxy;
            private readonly IAuditRepository _audit;
            private readonly LoginGate _gate;
            private readonly ISteamAuthService _steam;
            private readonly IHeaderCustomerGUID _customer = new CustomerHeader { CustomerGUID = Guid.NewGuid() };

            /// <param name="sessionResolves">Whether the gate's read finds the new session.</param>
            /// <param name="keptSessionLive">Whether EndEarlierSessions finds the new session still live.</param>
            /// <param name="readsFailAfterEnding">Whether every session read after EndEarlierSessions throws.</param>
            public Env(bool banned, bool loginsOpen = true, bool loginThrows = false, bool endEarlierThrows = false,
                bool sessionResolves = true, bool keptSessionLive = true, bool readsFailAfterEnding = false)
            {
                bool ended = false;
                (_usersProxy, _users) = Fake<IUsersRepository>.Create();
                Func<object[], object> login = loginThrows
                    ? _ => Task.FromException<PlayerLoginAndCreateSession>(new InvalidOperationException("23505: duplicate key value violates unique constraint"))
                    : _ => Task.FromResult(new PlayerLoginAndCreateSession { Authenticated = true, UserSessionGuid = SessionGUID, ErrorMessage = "" });
                _users.Handlers["LoginAndCreateSession"] = login;
                _users.Handlers["SteamLoginAndCreateSession"] = login;
                Func<object[], object> readSession = _ => ended && readsFailAfterEnding
                    ? Task.FromException<GetUserSession>(new InvalidOperationException("connection reset"))
                    : Task.FromResult(sessionResolves
                        ? new GetUserSession { UserGuid = UserGUID, UserSessionGUID = SessionGUID, Role = "Player" }
                        : null);
                // The gate reads GetUserSessionORM and the logout handler GetUserSession; both see the same session.
                _users.Handlers["GetUserSessionORM"] = readSession;
                _users.Handlers["GetUserSession"] = readSession;
                _users.Handlers["Logout"] = _ => Task.FromResult(new SuccessAndErrorMessage { Success = true });
                _users.Handlers["EndEarlierSessions"] = _ =>
                {
                    if (endEarlierThrows)
                    {
                        return Task.FromException<EarlierSessionsEnded>(new InvalidOperationException("connection refused"));
                    }
                    ended = true;
                    return Task.FromResult(keptSessionLive
                        ? new EarlierSessionsEnded { KeptSessionLive = true, Ended = new[] { Guid.NewGuid() } }
                        : new EarlierSessionsEnded { KeptSessionLive = false });
                };

                (ISanctionsRepository sanctions, Fake<ISanctionsRepository> sanctionsFake) = Fake<ISanctionsRepository>.Create();
                sanctionsFake.Handlers["GetActive"] = _ => Task.FromResult(new ActiveSanctions
                {
                    Ban = banned ? new Sanction { Kind = SanctionKinds.Ban, Active = true, Reason = "test" } : null
                });

                (IConsoleSettingsRepository settings, Fake<IConsoleSettingsRepository> settingsFake) = Fake<IConsoleSettingsRepository>.Create();
                settingsFake.Handlers["GetAll"] = _ => Task.FromResult<IReadOnlyDictionary<string, string>>(
                    new Dictionary<string, string> { [ConsoleSettingKeys.LoginsOpen] = loginsOpen ? "true" : "false" });

                (_audit, Audit) = Fake<IAuditRepository>.Create();
                Audit.Handlers["Add"] = _ => Task.CompletedTask;

                (_steam, Fake<ISteamAuthService> steamFake) = Fake<ISteamAuthService>.Create();
                steamFake.Handlers["ValidateAuthTicket"] = _ => Task.FromResult(new SteamTicketValidationResult { IsValid = true, SteamId = "76561198000000001" });
                steamFake.Handlers["GetPersonaName"] = _ => Task.FromResult("Persona");

                _gate = new LoginGate(sanctions, settings, _usersProxy);
            }

            public async Task<PlayerLoginAndCreateSession> Password(string email = "player@example.com", string password = "pw")
            {
                var request = new LoginAndCreateSessionRequest { Email = email, Password = password };
                request.SetData(_usersProxy, _customer, _audit, _gate);
                return Body(await request.Handle());
            }

            public async Task<PlayerLoginAndCreateSession> Steam()
            {
                var request = new SteamLoginAndCreateSessionRequest { SteamAuthTicket = "00" };
                request.SetData(_usersProxy, _steam, _customer, _audit, _gate);
                return Body(await request.Handle());
            }

            public Task<SuccessAndErrorMessage> Logout() =>
                new LogoutRequest(new LogoutDTO { UserSessionGUID = SessionGUID }, _usersProxy, _customer, _audit).Handle();

            public Guid[] LoggedOutSessions() =>
                _users.Calls.Where(c => c.Method == "Logout").Select(c => (Guid)c.Args[1]).ToArray();

            /// <summary>The kept session of each EndEarlierSessions call.</summary>
            public Guid[] EndedEarlierThan() =>
                _users.Calls.Where(c => c.Method == "EndEarlierSessions").Select(c => (Guid)c.Args[1]).ToArray();

            private static PlayerLoginAndCreateSession Body(IActionResult result) =>
                Assert.IsType<PlayerLoginAndCreateSession>(Assert.IsType<OkObjectResult>(result).Value);
        }

        private sealed class CustomerHeader : IHeaderCustomerGUID
        {
            public Guid CustomerGUID { get; set; }
        }
    }

    /// <summary>An interface fake: each method answers from <see cref="Handlers"/> by name, and every call is recorded.</summary>
    public class Fake<T> : DispatchProxy where T : class
    {
        public Dictionary<string, Func<object[], object>> Handlers { get; } = new();
        public List<(string Method, object[] Args)> Calls { get; } = new();

        public static (T Proxy, Fake<T> Fake) Create()
        {
            T proxy = Create<T, Fake<T>>();
            return (proxy, (Fake<T>)(object)proxy);
        }

        protected override object Invoke(MethodInfo targetMethod, object[] args)
        {
            Calls.Add((targetMethod.Name, args));
            return Handlers.TryGetValue(targetMethod.Name, out var handler)
                ? handler(args)
                : throw new NotImplementedException($"{typeof(T).Name}.{targetMethod.Name} is not faked.");
        }
    }
}
