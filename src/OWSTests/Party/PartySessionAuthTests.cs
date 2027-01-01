using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Grpc.Core;
using Microsoft.Extensions.Logging.Abstractions;
using OWSData.Models.StoredProcs;
using OWSData.Repositories.Interfaces;
using OWSParty.Service;
using OWSShared.Grpc;
using OWSTests.Grpc;
using OWSShared.Implementations;
using PartyServiceApp.Protos;
using Serilog.Events;
using Xunit;

namespace OWSTests.Party
{
    /// <summary>
    /// With OWS_GRPC_REQUIRE_SESSION_AUTH on, SendPartyMsg only acts for the character the caller's session
    /// has selected; the names in the request body are not trusted. With it off, behaviour is unchanged.
    /// </summary>
    [Collection(SessionAuthEnvironmentCollection.Name)]
    public class PartySessionAuthTests
    {
        private static readonly Guid CustomerGuid = Guid.NewGuid();
        private static readonly Guid LeaderSession = Guid.NewGuid();
        private static readonly Guid OtherSession = Guid.NewGuid();
        private const string LeaderName = "Leader";
        private const string MemberName = "Member";
        private const string OtherName = "Other";

        [Theory]
        [InlineData(PartyAction.MessageTypeKick)]
        [InlineData(PartyAction.MessageTypeDismiss)]
        public async Task SessionAuthOn_NoMetadata_IsUnauthenticated(PartyAction action)
        {
            using SessionAuthFlag flag = new SessionAuthFlag(true);
            (PartyService service, List<string> repositoryCalls) = CreateService();

            RpcException ex = await Assert.ThrowsAsync<RpcException>(() => service.SendPartyMsg(LeaderRequest(action), new TestServerCallContext()));

            Assert.Equal(StatusCode.Unauthenticated, ex.StatusCode);
            Assert.Empty(repositoryCalls);
        }

        [Theory]
        [InlineData(PartyAction.MessageTypeKick)]
        [InlineData(PartyAction.MessageTypeDismiss)]
        [InlineData(PartyAction.MessageTypeMakeLead)]
        public async Task SessionAuthOn_OtherCharactersSessionNamingLeader_IsUnauthenticated(PartyAction action)
        {
            using SessionAuthFlag flag = new SessionAuthFlag(true);
            (PartyService service, List<string> repositoryCalls) = CreateService();

            RpcException ex = await Assert.ThrowsAsync<RpcException>(() => service.SendPartyMsg(LeaderRequest(action), SessionContext(OtherSession)));

            Assert.Equal(StatusCode.Unauthenticated, ex.StatusCode);
            Assert.Empty(repositoryCalls);
        }

        [Fact]
        public async Task SessionAuthOn_AskAsSomeoneElse_IsUnauthenticated()
        {
            using SessionAuthFlag flag = new SessionAuthFlag(true);
            (PartyService service, _) = CreateService();
            PartyToSend ask = new PartyToSend { CustomerGuid = CustomerGuid.ToString(), PartyAction = PartyAction.MessageTypeAsk };
            ask.PartyMembers.Add(new PartyMemberInfo { CharName = LeaderName });
            ask.PartyMembers.Add(new PartyMemberInfo { CharName = MemberName });

            RpcException ex = await Assert.ThrowsAsync<RpcException>(() => service.SendPartyMsg(ask, SessionContext(OtherSession)));

            Assert.Equal(StatusCode.Unauthenticated, ex.StatusCode);
        }

        [Fact]
        public async Task SessionAuthOn_SessionForAnotherCustomer_IsUnauthenticated()
        {
            using SessionAuthFlag flag = new SessionAuthFlag(true);
            (PartyService service, List<string> repositoryCalls) = CreateService();

            RpcException ex = await Assert.ThrowsAsync<RpcException>(
                () => service.SendPartyMsg(LeaderRequest(PartyAction.MessageTypeKick), SessionContext(LeaderSession, Guid.NewGuid())));

            Assert.Equal(StatusCode.Unauthenticated, ex.StatusCode);
            Assert.Empty(repositoryCalls);
        }

        [Theory]
        [InlineData(PartyAction.MessageTypeKick, "LeaveParty")]
        [InlineData(PartyAction.MessageTypeDismiss, "LeaveParty")]
        [InlineData(PartyAction.MessageTypeMakeLead, "ChangePartyLeader")]
        public async Task SessionAuthOn_LeadersOwnSession_Succeeds(PartyAction action, string expectedCall)
        {
            using SessionAuthFlag flag = new SessionAuthFlag(true);
            (PartyService service, List<string> repositoryCalls) = CreateService();

            await service.SendPartyMsg(LeaderRequest(action), SessionContext(LeaderSession));

            Assert.Equal(new[] { expectedCall }, repositoryCalls);
        }

        [Theory]
        [InlineData(PartyAction.MessageTypeKick, "LeaveParty")]
        [InlineData(PartyAction.MessageTypeDismiss, "LeaveParty")]
        [InlineData(PartyAction.MessageTypeMakeLead, "ChangePartyLeader")]
        public async Task SessionAuthOn_ConflictingActorGuid_UsesSessionName(PartyAction action, string expectedCall)
        {
            using SessionAuthFlag flag = new SessionAuthFlag(true);
            PartyToSend forwarded = null;
            (PartyService service, List<string> repositoryCalls) = CreateService(request => forwarded = request.Clone());
            string leaderGuid = Guid.NewGuid().ToString();
            PartyToSend request = LeaderRequest(action);
            request.PartyMembers[0].CharName = OtherName;
            request.PartyMembers[0].CharGuid = leaderGuid;
            if (request.PartyMembers.Count > 1)
            {
                request.PartyMembers[1].CharName = LeaderName;
                request.PartyMembers[1].CharGuid = leaderGuid;
            }

            await service.SendPartyMsg(request, SessionContext(OtherSession));

            Assert.Equal(new[] { expectedCall }, repositoryCalls);
            Assert.Equal(OtherName, forwarded.PartyMembers[0].CharName);
            Assert.Empty(forwarded.PartyMembers[0].CharGuid);
            if (request.PartyMembers.Count > 1)
            {
                Assert.Equal(leaderGuid, forwarded.PartyMembers[1].CharGuid);
            }
        }

        [Fact]
        public async Task SessionAuthOn_LeaveWithOwnSession_Succeeds()
        {
            using SessionAuthFlag flag = new SessionAuthFlag(true);
            (PartyService service, List<string> repositoryCalls) = CreateService();
            PartyToSend leave = new PartyToSend
            {
                CustomerGuid = CustomerGuid.ToString(),
                PartyAction = PartyAction.MessageTypeLeave,
                PartyInfo = new PartyInfo { PartyGuid = Guid.NewGuid().ToString() }
            };
            leave.PartyMembers.Add(new PartyMemberInfo { CharName = OtherName });

            await service.SendPartyMsg(leave, SessionContext(OtherSession));

            Assert.Equal(new[] { "LeaveParty" }, repositoryCalls);
        }

        [Fact]
        public async Task SessionAuthOff_NoMetadata_IsUnchanged()
        {
            using SessionAuthFlag flag = new SessionAuthFlag(false);
            (PartyService service, List<string> repositoryCalls) = CreateService();

            await service.SendPartyMsg(LeaderRequest(PartyAction.MessageTypeKick), new TestServerCallContext());

            Assert.Equal(new[] { "LeaveParty" }, repositoryCalls);
        }

        // Every refusal still logs Service and Reason for the alert, plus the method and the check that refused it.
        public static TheoryData<string, string, string> SendPartyMsgRejections => new TheoryData<string, string, string>
        {
            { "no_credentials", "no_credentials", "no_credentials" },
            { "customer_mismatch", "invalid_session", "customer_mismatch" },
            { "session_missing_or_expired", "invalid_session", "session_missing_or_expired" },
            { "character_mismatch", "invalid_session", "character_mismatch" },
            { "no_actor", "invalid_session", "no_actor" },
        };

        [Theory]
        [MemberData(nameof(SendPartyMsgRejections))]
        public async Task SessionAuthOn_SendPartyMsgRejection_LogsMethodAndCause(string scenario, string expectedReason, string expectedCause)
        {
            using SessionAuthFlag flag = new SessionAuthFlag(true);
            using RejectionLog log = new RejectionLog();
            (PartyService service, List<string> repositoryCalls) = CreateService();
            PartyToSend request = LeaderRequest(PartyAction.MessageTypeKick);
            TestServerCallContext context = scenario switch
            {
                "no_credentials" => new TestServerCallContext(),
                "customer_mismatch" => SessionContext(LeaderSession, Guid.NewGuid()),
                "session_missing_or_expired" => SessionContext(Guid.NewGuid()),
                "character_mismatch" => SessionContext(OtherSession),
                _ => SessionContext(LeaderSession)
            };
            if (scenario == "no_actor")
            {
                // A leader action whose body marks no one party_leader has no acting character.
                request.PartyMembers[0].PartyLeader = false;
            }

            RpcException ex = await Assert.ThrowsAsync<RpcException>(() => service.SendPartyMsg(request, context));

            Assert.Equal(StatusCode.Unauthenticated, ex.StatusCode);
            Assert.Empty(repositoryCalls);
            log.AssertSingle("party", expectedReason, "/party.PartyApp/SendPartyMsg", expectedCause);
        }

        [Theory]
        [InlineData("customer_mismatch")]
        [InlineData("session_missing_or_expired")]
        [InlineData("character_mismatch")]
        public async Task SessionAuthOn_RegisterPartyRejection_LogsMethodAndCause(string expectedCause)
        {
            using SessionAuthFlag flag = new SessionAuthFlag(true);
            using RejectionLog log = new RejectionLog();
            (PartyService service, _) = CreateService();
            PartyRegister request = new PartyRegister { CustomerGuid = CustomerGuid.ToString(), UserId = "1", UserName = LeaderName };
            TestServerCallContext context = expectedCause switch
            {
                "customer_mismatch" => SessionContext(LeaderSession, Guid.NewGuid()),
                "session_missing_or_expired" => SessionContext(Guid.NewGuid()),
                _ => SessionContext(OtherSession)
            };
            context.MethodName = "/party.PartyApp/RegisterParty";

            RpcException ex = await Assert.ThrowsAsync<RpcException>(
                () => service.RegisterParty(request, null, context));

            Assert.Equal(StatusCode.Unauthenticated, ex.StatusCode);
            Assert.Equal(expectedCause == "character_mismatch" ? expectedCause : null,
                ex.Trailers.GetValue("party-auth-reason"));
            Assert.False(PartyService._partyClients.ContainsKey(LeaderName));
            log.AssertSingle("party", "invalid_session", "/party.PartyApp/RegisterParty", expectedCause);
        }

        [Theory]
        [InlineData(OtherName)]
        [InlineData("")]
        public async Task RegisterParty_RepeatedMismatch_ThrottlesOnlyThatSessionBeforeLookup(string selectedName)
        {
            using SessionAuthFlag flag = new SessionAuthFlag(true);
            using RejectionLog log = new RejectionLog();
            Guid session = Guid.NewGuid();
            int lookups = 0;
            IUsersRepository users = FakeRepository.Create<IUsersRepository>((method, args) =>
            {
                Assert.Equal(nameof(IUsersRepository.GetUserSession), method.Name);
                lookups++;
                return Task.FromResult(new GetUserSession { UserGuid = Guid.NewGuid(), SelectedCharacterName = selectedName });
            });
            var request = new PartyRegister { CustomerGuid = CustomerGuid.ToString(), UserName = LeaderName };

            Task<RpcException> Register(Guid id)
            {
                // Each RPC can get a fresh service instance, even on the same connection.
                var service = new PartyService(null, users, new HeaderCustomerGUID(), NullLogger<PartyService>.Instance);
                return Assert.ThrowsAsync<RpcException>(() => service.RegisterParty(request, null, SessionContext(id)));
            }

            for (int attempt = 0; attempt < 3; attempt++)
            {
                RpcException rejected = await Register(session);
                Assert.Equal(StatusCode.Unauthenticated, rejected.StatusCode);
            }

            RpcException throttled = await Register(session);
            Assert.Equal(StatusCode.ResourceExhausted, throttled.StatusCode);
            Assert.Equal("character_mismatch", throttled.Trailers.GetValue("party-auth-reason"));
            Assert.Equal(3, lookups);
            Assert.Equal(3, log.Rejections.Count);
            Assert.Equal(StatusCode.Unauthenticated, (await Register(Guid.NewGuid())).StatusCode);
            Assert.Equal(4, lookups);
        }

        [Fact]
        public async Task RegisterParty_SuccessClearsEarlierRejections()
        {
            using SessionAuthFlag flag = new SessionAuthFlag(true);
            (PartyService service, List<string> calls) = CreateService();
            var request = new PartyRegister { CustomerGuid = CustomerGuid.ToString(), UserName = OtherName };

            async Task ExpectMismatch()
            {
                RpcException ex = await Assert.ThrowsAsync<RpcException>(() =>
                    service.RegisterParty(request, null, SessionContext(LeaderSession)));
                Assert.Equal(StatusCode.Unauthenticated, ex.StatusCode);
            }

            await ExpectMismatch();
            await ExpectMismatch();

            using var stop = new CancellationTokenSource();
            var context = SessionContext(LeaderSession);
            context.CallCancellation = stop.Token;
            Task stream = service.RegisterParty(new PartyRegister
            {
                CustomerGuid = CustomerGuid.ToString(), UserName = LeaderName
            }, null, context);
            stop.Cancel();
            await stream;
            Assert.Equal(new[] { nameof(ICharactersRepository.GetInitialPartySettings) }, calls);

            await ExpectMismatch();
            await ExpectMismatch();
        }

        [Fact]
        public async Task SessionAuthOn_AuthorizedAction_LogsNoRejection()
        {
            using SessionAuthFlag flag = new SessionAuthFlag(true);
            using RejectionLog log = new RejectionLog();
            (PartyService service, _) = CreateService();

            await service.SendPartyMsg(LeaderRequest(PartyAction.MessageTypeKick), SessionContext(LeaderSession));

            Assert.Empty(log.Rejections);
        }

        // A zone retrying with one dead session must read as one actor, and two dead sessions as two, so the
        // alert can count distinct sessions instead of raw refusals.
        [Fact]
        public async Task SessionAuthOn_Rejections_CarryAStableSessionTagPerSession()
        {
            using SessionAuthFlag flag = new SessionAuthFlag(true);
            using RejectionLog log = new RejectionLog();
            (PartyService service, _) = CreateService();
            Guid deadSession = Guid.NewGuid();
            Guid otherDeadSession = Guid.NewGuid();
            PartyRegister register = new PartyRegister { CustomerGuid = CustomerGuid.ToString(), UserId = "1", UserName = LeaderName };

            foreach (Guid session in new[] { deadSession, deadSession, otherDeadSession })
            {
                TestServerCallContext context = SessionContext(session);
                context.MethodName = "/party.PartyApp/RegisterParty";
                await Assert.ThrowsAsync<RpcException>(() => service.RegisterParty(register, null, context));
            }
            await Assert.ThrowsAsync<RpcException>(() => service.SendPartyMsg(LeaderRequest(PartyAction.MessageTypeKick), SessionContext(deadSession)));
            await Assert.ThrowsAsync<RpcException>(() => service.SendPartyMsg(LeaderRequest(PartyAction.MessageTypeKick), new TestServerCallContext()));

            List<string> tags = log.Rejections.Select(e => (string)RejectionLog.Property(e, "Session")).ToList();
            Assert.Equal(5, tags.Count);
            Assert.Matches("^[0-9a-f]{8}$", tags[0]);
            Assert.Equal(tags[0], tags[1]);
            Assert.NotEqual(tags[0], tags[2]);
            Assert.Equal(tags[0], tags[3]);
            Assert.Equal(GrpcSessionAuth.NoSessionTag, tags[4]);
            Assert.Equal(GrpcSessionAuth.SessionTag(SessionContext(deadSession)), tags[0]);

            // The tag stands in for the session GUID, a bearer credential, which must not reach the log.
            foreach (LogEvent rejection in log.Rejections)
            {
                string rendered = rejection.RenderMessage() + string.Join(" ", rejection.Properties.Values);
                Assert.DoesNotContain(deadSession.ToString("N")[..8], rendered, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(otherDeadSession.ToString("N")[..8], rendered, StringComparison.OrdinalIgnoreCase);
            }
        }

        private static PartyToSend LeaderRequest(PartyAction action)
        {
            PartyToSend request = new PartyToSend
            {
                CustomerGuid = CustomerGuid.ToString(),
                PartyAction = action,
                PartyInfo = new PartyInfo { PartyGuid = Guid.NewGuid().ToString() }
            };
            request.PartyMembers.Add(new PartyMemberInfo { CharName = LeaderName, PartyLeader = true });
            if (action != PartyAction.MessageTypeDismiss)
            {
                request.PartyMembers.Add(new PartyMemberInfo { CharName = MemberName });
            }

            return request;
        }

        internal static TestServerCallContext SessionContext(Guid userSessionGuid, Guid? customerGuid = null)
        {
            TestServerCallContext context = new TestServerCallContext();
            context.Headers.Add(GrpcSessionAuth.CustomerGuidHeader, (customerGuid ?? CustomerGuid).ToString());
            context.Headers.Add(GrpcSessionAuth.UserSessionGuidHeader, userSessionGuid.ToString());
            return context;
        }

        private static (PartyService, List<string>) CreateService(Action<PartyToSend> captureRequest = null)
        {
            List<string> repositoryCalls = new List<string>();

            ICharactersRepository characters = FakeRepository.Create<ICharactersRepository>((method, args) =>
            {
                repositoryCalls.Add(method.Name);
                captureRequest?.Invoke((PartyToSend)args[1]);
                return Task.FromResult(new PartyToSend());
            });

            IUsersRepository users = FakeRepository.Create<IUsersRepository>((method, args) =>
            {
                Assert.Equal(nameof(IUsersRepository.GetUserSession), method.Name);
                Guid customer = (Guid)args[0];
                Guid session = (Guid)args[1];
                string selectedCharacter = customer != CustomerGuid ? null
                    : session == LeaderSession ? LeaderName
                    : session == OtherSession ? OtherName
                    : null;

                return Task.FromResult(selectedCharacter == null
                    ? null
                    : new GetUserSession { CustomerGuid = customer, UserGuid = Guid.NewGuid(), UserSessionGUID = session, SelectedCharacterName = selectedCharacter });
            });

            PartyService service = new PartyService(characters, users, new HeaderCustomerGUID(), NullLogger<PartyService>.Instance);
            return (service, repositoryCalls);
        }

        internal sealed class SessionAuthFlag : IDisposable
        {
            private const string Variable = "OWS_GRPC_REQUIRE_SESSION_AUTH";
            private readonly string _previous;

            public SessionAuthFlag(bool required)
            {
                _previous = Environment.GetEnvironmentVariable(Variable);
                Environment.SetEnvironmentVariable(Variable, required ? "true" : "false");
            }

            public void Dispose()
            {
                Environment.SetEnvironmentVariable(Variable, _previous);
            }
        }
    }

    /// <summary>Interface stub that routes every call to a handler, so a test only fakes the methods it reaches.</summary>
    public class FakeRepository : DispatchProxy
    {
        private Func<MethodInfo, object[], object> _handler;

        public static T Create<T>(Func<MethodInfo, object[], object> handler) where T : class
        {
            T proxy = Create<T, FakeRepository>();
            ((FakeRepository)(object)proxy)._handler = handler;
            return proxy;
        }

        protected override object Invoke(MethodInfo targetMethod, object[] args)
        {
            return _handler(targetMethod, args);
        }
    }

    public class TestServerCallContext : ServerCallContext
    {
        public Metadata Headers { get; } = new Metadata();
        public string MethodName { get; set; } = "/party.PartyApp/SendPartyMsg";
        public CancellationToken CallCancellation { get; set; }

        protected override string MethodCore => MethodName;
        protected override string HostCore => "localhost";
        protected override string PeerCore => "ipv4:127.0.0.1:0";
        protected override DateTime DeadlineCore => DateTime.MaxValue;
        protected override Metadata RequestHeadersCore => Headers;
        protected override CancellationToken CancellationTokenCore => CallCancellation;
        protected override Metadata ResponseTrailersCore { get; } = new Metadata();
        protected override Status StatusCore { get; set; }
        protected override WriteOptions WriteOptionsCore { get; set; }
        protected override AuthContext AuthContextCore => new AuthContext(null, new Dictionary<string, List<AuthProperty>>());

        protected override ContextPropagationToken CreatePropagationTokenCore(ContextPropagationOptions options) => throw new NotSupportedException();
        protected override Task WriteResponseHeadersAsyncCore(Metadata responseHeaders) => Task.CompletedTask;
    }
}
