using System;
using System.Collections.Concurrent;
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
            Assert.False(PartyService._partyClients.ContainsKey(LeaderName));
            log.AssertSingle("party", "invalid_session", "/party.PartyApp/RegisterParty", expectedCause);
        }

        // Logout or the 72h cutoff removes the session; selecting another character changes its name. Either way
        // an open RegisterParty stream must end on its own, without the transport cancelling the call.
        [Theory]
        [InlineData(null, "session_missing_or_expired")]
        [InlineData("Different character", "character_mismatch")]
        public async Task SessionAuthOn_SessionInvalidatedWhileIdle_EndsRegisterPartyAndStopsDelivery(string newCharacterName, string expectedCause)
        {
            using SessionAuthFlag flag = new SessionAuthFlag(true);
            using RejectionLog log = new RejectionLog();
            TimeSpan timeout = TimeSpan.FromSeconds(5);
            string name = "Stale-" + Guid.NewGuid().ToString("N");
            string asker = "Asker-" + Guid.NewGuid().ToString("N");
            Guid user = Guid.NewGuid();
            Guid staleSession = Guid.NewGuid();
            Guid replacementSession = Guid.NewGuid();
            Guid askerSession = Guid.NewGuid();
            ConcurrentDictionary<Guid, GetUserSession> sessions = new ConcurrentDictionary<Guid, GetUserSession>();
            sessions[staleSession] = new GetUserSession { UserGuid = user, SelectedCharacterName = name };
            sessions[replacementSession] = new GetUserSession { UserGuid = user, SelectedCharacterName = name };
            sessions[askerSession] = new GetUserSession { UserGuid = Guid.NewGuid(), SelectedCharacterName = asker };

            IUsersRepository users = FakeRepository.Create<IUsersRepository>((method, args) =>
            {
                Assert.Equal(nameof(IUsersRepository.GetUserSession), method.Name);
                return Task.FromResult(sessions.GetValueOrDefault((Guid)args[1]));
            });
            ICharactersRepository characters = FakeRepository.Create<ICharactersRepository>((method, args) =>
                method.Name == nameof(ICharactersRepository.GetInitialPartySettings)
                    ? Task.FromResult(new PartyToSend())
                    : throw new NotSupportedException(method.Name));
            PartyService service = new FastRecheckPartyService(characters, users);

            RecordingWriter staleWriter = new RecordingWriter();
            Task stale = service.RegisterParty(Register(name), staleWriter, RegisterContext(staleSession));
            ClientInfo staleClient = await WaitForRegistration(name, staleWriter, timeout);
            await service.SendPartyMsg(Ask(asker, name), SessionContext(askerSession));
            Assert.Single(staleWriter.Written);

            // A re-login opens a replacement stream for the same character before the old one goes away.
            using CancellationTokenSource replacementCall = new CancellationTokenSource();
            RecordingWriter replacementWriter = new RecordingWriter();
            TestServerCallContext replacementContext = RegisterContext(replacementSession);
            replacementContext.CallCancellation = replacementCall.Token;
            Task replacement = service.RegisterParty(Register(name), replacementWriter, replacementContext);
            ClientInfo replacementClient = await WaitForRegistration(name, replacementWriter, timeout);

            if (newCharacterName == null)
            {
                Assert.True(sessions.TryRemove(staleSession, out _));
            }
            else
            {
                sessions[staleSession] = new GetUserSession { UserGuid = user, SelectedCharacterName = newCharacterName };
            }

            RpcException ex = await Assert.ThrowsAsync<RpcException>(() => stale.WaitAsync(timeout));
            Assert.Equal(StatusCode.Unauthenticated, ex.StatusCode);
            log.AssertSingle("party", "invalid_session", "/party.PartyApp/RegisterParty", expectedCause);

            // Traffic that had already reached the closed registration is refused, not written to its stream.
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => staleClient.WriteAsync(Ask(asker, name)).WaitAsync(timeout));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => staleClient.WriteAsync(Ask(asker, name), rosterUpdate: true).WaitAsync(timeout));
            Assert.Single(staleWriter.Written);

            // The stale stream's cleanup leaves the replacement registered and receiving.
            Assert.True(PartyService._partyClients.TryGetValue(name, out ClientInfo registered));
            Assert.Same(replacementClient, registered);
            await service.SendPartyMsg(Ask(asker, name), SessionContext(askerSession));
            Assert.Single(replacementWriter.Written);
            Assert.False(replacement.IsCompleted);

            replacementCall.Cancel();
            await replacement.WaitAsync(timeout);
            Assert.False(PartyService._partyClients.ContainsKey(name));
        }

        // A session invalidated while the startup snapshot read is still pending cancels that read's database work.
        // The call stays open, holding its connection lease, until the read exits, and then ends Unauthenticated.
        // The snapshot the read returned never reaches the stream.
        [Theory]
        [InlineData(null, "session_missing_or_expired")]
        [InlineData("Different character", "character_mismatch")]
        public async Task SessionAuthOn_SessionInvalidatedDuringSnapshotRead_EndsWithoutWritingSnapshot(string newCharacterName, string expectedCause)
        {
            using SessionAuthFlag flag = new SessionAuthFlag(true);
            using RejectionLog log = new RejectionLog();
            TimeSpan timeout = TimeSpan.FromSeconds(5);
            string name = "Snapshot-" + Guid.NewGuid().ToString("N");
            Guid user = Guid.NewGuid();
            Guid session = Guid.NewGuid();
            ConcurrentDictionary<Guid, GetUserSession> sessions = new ConcurrentDictionary<Guid, GetUserSession>();
            sessions[session] = new GetUserSession { UserGuid = user, SelectedCharacterName = name };

            TaskCompletionSource readStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource readCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource<PartyToSend> snapshotRead = new TaskCompletionSource<PartyToSend>(TaskCreationOptions.RunContinuationsAsynchronously);
            IUsersRepository users = FakeRepository.Create<IUsersRepository>((method, args) =>
            {
                Assert.Equal(nameof(IUsersRepository.GetUserSession), method.Name);
                return Task.FromResult(sessions.GetValueOrDefault((Guid)args[1]));
            });
            ICharactersRepository characters = FakeRepository.Create<ICharactersRepository>((method, args) =>
            {
                if (method.Name != nameof(ICharactersRepository.GetInitialPartySettings))
                {
                    throw new NotSupportedException(method.Name);
                }
                ((CancellationToken)args[2]).Register(() => readCancelled.TrySetResult());
                readStarted.TrySetResult();
                return snapshotRead.Task;
            });
            PartyService service = new FastRecheckPartyService(characters, users);

            RecordingWriter writer = new RecordingWriter();
            TestServerCallContext context = RegisterContext(session);
            context.Headers.Add("party-snapshot-v1", "1");
            Task call = service.RegisterParty(Register(name), writer, context);
            await readStarted.Task.WaitAsync(timeout);

            if (newCharacterName == null)
            {
                Assert.True(sessions.TryRemove(session, out _));
            }
            else
            {
                sessions[session] = new GetUserSession { UserGuid = user, SelectedCharacterName = newCharacterName };
            }

            // The read's database work is cancelled, and the call waits for it to exit instead of abandoning it.
            await readCancelled.Task.WaitAsync(timeout);
            await Task.Delay(100);
            Assert.False(call.IsCompleted);

            // A read that still returns rows after the cancellation (it finished first) is not written.
            PartyToSend snapshot = new PartyToSend { CustomerGuid = CustomerGuid.ToString(), PartyInfo = new PartyInfo { PartyGuid = Guid.NewGuid().ToString() } };
            snapshot.PartyMembers.Add(new PartyMemberInfo { CharName = name, PartyLeader = true });
            snapshotRead.SetResult(snapshot);

            RpcException ex = await Assert.ThrowsAsync<RpcException>(() => call.WaitAsync(timeout));
            Assert.Equal(StatusCode.Unauthenticated, ex.StatusCode);
            log.AssertSingle("party", "invalid_session", "/party.PartyApp/RegisterParty", expectedCause);
            Assert.False(PartyService._partyClients.ContainsKey(name));
            Assert.Empty(writer.Written);
        }

        // A broadcast re-reading the roster for a stream holds that stream's write turn while the read is pending;
        // others queue behind it. Invalidating the session must cancel the read and release the queued
        // broadcasts at once, so a stale recipient can't hold up replication to live members.
        [Fact]
        public async Task SessionAuthOn_SessionInvalidatedDuringRosterRefresh_ReleasesQueuedBroadcasts()
        {
            using SessionAuthFlag flag = new SessionAuthFlag(true);
            using RejectionLog log = new RejectionLog();
            TimeSpan timeout = TimeSpan.FromSeconds(5);
            string name = "Refresh-" + Guid.NewGuid().ToString("N");
            Guid user = Guid.NewGuid();
            Guid session = Guid.NewGuid();
            string asker = "Asker-" + Guid.NewGuid().ToString("N");
            Guid askerSession = Guid.NewGuid();
            ConcurrentDictionary<Guid, GetUserSession> sessions = new ConcurrentDictionary<Guid, GetUserSession>();
            sessions[session] = new GetUserSession { UserGuid = user, SelectedCharacterName = name };
            sessions[askerSession] = new GetUserSession { UserGuid = Guid.NewGuid(), SelectedCharacterName = asker };

            int reads = 0;
            TaskCompletionSource refreshStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource refreshCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource refreshExits = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            IUsersRepository users = FakeRepository.Create<IUsersRepository>((method, args) =>
            {
                Assert.Equal(nameof(IUsersRepository.GetUserSession), method.Name);
                return Task.FromResult(sessions.GetValueOrDefault((Guid)args[1]));
            });
            ICharactersRepository characters = FakeRepository.Create<ICharactersRepository>((method, args) =>
            {
                if (method.Name != nameof(ICharactersRepository.GetInitialPartySettings))
                {
                    throw new NotSupportedException(method.Name);
                }
                if (Interlocked.Increment(ref reads) == 1)
                {
                    return Task.FromResult(new PartyToSend());
                }

                // Later reads are roster refreshes: they run until cancelled, then exit when the test lets them.
                CancellationToken token = (CancellationToken)args[2];
                token.Register(() => refreshCancelled.TrySetResult());
                refreshStarted.TrySetResult();
                return RefreshUntilCancelled(token);
            });
            async Task<PartyToSend> RefreshUntilCancelled(CancellationToken token)
            {
                await refreshCancelled.Task;
                await refreshExits.Task;
                throw new OperationCanceledException(token);
            }
            PartyService service = new FastRecheckPartyService(characters, users);

            RecordingWriter writer = new RecordingWriter();
            TestServerCallContext context = RegisterContext(session);
            context.Headers.Add("party-snapshot-v1", "1");
            Task call = service.RegisterParty(Register(name), writer, context);
            await WaitForRegistration(name, writer, timeout);
            DateTime deadline = DateTime.UtcNow + timeout;
            while (writer.Written.Count == 0)
            {
                Assert.True(DateTime.UtcNow < deadline, "The startup snapshot was never written.");
                await Task.Delay(10);
            }

            PartyToSend update = new PartyToSend
            {
                CustomerGuid = CustomerGuid.ToString(),
                PartyAction = PartyAction.MessageTypeAdd,
                PartyInfo = new PartyInfo { PartyGuid = Guid.NewGuid().ToString() }
            };
            update.PartyMembers.Add(new PartyMemberInfo { CharName = name });
            Task refreshing = PartyService.BroadcastPartyUpdate(update.PartyMembers, update);
            await refreshStarted.Task.WaitAsync(timeout);
            Task queued = PartyService.BroadcastPartyUpdate(update.PartyMembers, update);
            Task queuedAsk = service.SendPartyMsg(Ask(asker, name), SessionContext(askerSession));
            await Task.Delay(100);
            Assert.False(queued.IsCompleted);
            Assert.False(queuedAsk.IsCompleted);

            sessions.TryRemove(session, out _);

            RpcException ex = await Assert.ThrowsAsync<RpcException>(() => call.WaitAsync(timeout));
            Assert.Equal(StatusCode.Unauthenticated, ex.StatusCode);
            log.AssertSingle("party", "invalid_session", "/party.PartyApp/RegisterParty", "session_missing_or_expired");
            await refreshCancelled.Task.WaitAsync(timeout);

            // Every waiting sender finishes while the cancelled roster read is still exiting, and the ask is
            // dropped like one to a character with no stream rather than failing the asker's action.
            await Task.WhenAll(refreshing, queued, queuedAsk).WaitAsync(timeout);

            refreshExits.SetResult();
            await Task.Delay(100);
            Assert.Single(writer.Written);
        }

        private static PartyRegister Register(string userName) =>
            new PartyRegister { CustomerGuid = CustomerGuid.ToString(), UserId = "1", UserName = userName };

        private static TestServerCallContext RegisterContext(Guid session)
        {
            TestServerCallContext context = SessionContext(session);
            context.MethodName = "/party.PartyApp/RegisterParty";
            return context;
        }

        private static PartyToSend Ask(string from, string to)
        {
            PartyToSend ask = new PartyToSend { CustomerGuid = CustomerGuid.ToString(), PartyAction = PartyAction.MessageTypeAsk };
            ask.PartyMembers.Add(new PartyMemberInfo { CharName = from });
            ask.PartyMembers.Add(new PartyMemberInfo { CharName = to });
            return ask;
        }

        private static async Task<ClientInfo> WaitForRegistration(string name, RecordingWriter writer, TimeSpan timeout)
        {
            DateTime deadline = DateTime.UtcNow + timeout;
            while (!PartyService._partyClients.TryGetValue(name, out ClientInfo client) || client.ServerStreamWriter != writer)
            {
                Assert.True(DateTime.UtcNow < deadline, $"{name} never registered its party stream.");
                await Task.Delay(10);
            }
            return PartyService._partyClients[name];
        }

        private sealed class FastRecheckPartyService : PartyService
        {
            public FastRecheckPartyService(ICharactersRepository characters, IUsersRepository users)
                : base(characters, users, new HeaderCustomerGUID(), NullLogger<PartyService>.Instance) { }

            protected override TimeSpan SessionRecheckInterval => TimeSpan.FromMilliseconds(25);
        }

        private sealed class RecordingWriter : IServerStreamWriter<PartyToSend>
        {
            private readonly List<PartyToSend> _written = new List<PartyToSend>();

            public IReadOnlyList<PartyToSend> Written
            {
                get
                {
                    lock (_written)
                    {
                        return _written.ToArray();
                    }
                }
            }

            public WriteOptions WriteOptions { get; set; }

            public Task WriteAsync(PartyToSend message)
            {
                lock (_written)
                {
                    _written.Add(message);
                }
                return Task.CompletedTask;
            }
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

        protected override string MethodCore => MethodName;
        protected override string HostCore => "localhost";
        protected override string PeerCore => "ipv4:127.0.0.1:0";
        protected override DateTime DeadlineCore => DateTime.MaxValue;
        protected override Metadata RequestHeadersCore => Headers;
        public CancellationToken CallCancellation { get; set; }
        protected override CancellationToken CancellationTokenCore => CallCancellation;
        protected override Metadata ResponseTrailersCore { get; } = new Metadata();
        protected override Status StatusCore { get; set; }
        protected override WriteOptions WriteOptionsCore { get; set; }
        protected override AuthContext AuthContextCore => new AuthContext(null, new Dictionary<string, List<AuthProperty>>());

        protected override ContextPropagationToken CreatePropagationTokenCore(ContextPropagationOptions options) => throw new NotSupportedException();
        protected override Task WriteResponseHeadersAsyncCore(Metadata responseHeaders) => Task.CompletedTask;
    }
}
