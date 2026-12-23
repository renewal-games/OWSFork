using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Grpc.Core;
using Microsoft.Extensions.Logging.Abstractions;
using OWSData.Repositories.Interfaces;
using OWSParty.Service;
using OWSShared.Implementations;
using OWSTests.Grpc;
using PartyServiceApp.Protos;
using Xunit;

namespace OWSTests.Party
{
    /// <summary>
    /// A kick or leave is committed before it is broadcast. A removed member whose party stream dies
    /// mid-write must not stop the remaining members from receiving the new roster.
    /// </summary>
    [Collection(SessionAuthEnvironmentCollection.Name)]
    public class PartyBroadcastFailureTests
    {
        private static readonly Guid CustomerGuid = Guid.NewGuid();

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Kick_SnapshotReadFails_RetriesOrEndsRegistration(bool persistentFailure)
        {
            using PartySessionAuthTests.SessionAuthFlag flag = new PartySessionAuthTests.SessionAuthFlag(false);
            using CancellationTokenSource cancellation = new CancellationTokenSource();
            string removedName = "Removed" + Guid.NewGuid().ToString("N");
            PartyToSend kick = new PartyToSend
            {
                CustomerGuid = CustomerGuid.ToString(),
                PartyAction = PartyAction.MessageTypeKick,
                PartyInfo = new PartyInfo { PartyGuid = Guid.NewGuid().ToString() }
            };
            kick.PartyMembers.Add(new PartyMemberInfo { CharName = "Leader" + Guid.NewGuid().ToString("N"), PartyLeader = true });
            kick.PartyMembers.Add(new PartyMemberInfo { CharName = removedName });

            int reads = 0;
            ICharactersRepository characters = FakeRepository.Create<ICharactersRepository>((method, args) =>
            {
                if (method.Name == nameof(ICharactersRepository.LeaveParty))
                {
                    PartyToSend remaining = kick.Clone();
                    remaining.PartyMembers.RemoveAt(1);
                    return Task.FromResult(remaining);
                }
                Assert.Equal(nameof(ICharactersRepository.GetInitialPartySettings), method.Name);
                if (++reads == 1)
                {
                    return Task.FromResult(kick.Clone());
                }
                if (reads == 2 || persistentFailure)
                {
                    throw new TimeoutException("Roster read failed.");
                }
                return Task.FromResult(new PartyToSend());
            });
            PartyService service = new PartyService(characters, null, new HeaderCustomerGUID(), NullLogger<PartyService>.Instance);
            RecordingStreamWriter stream = new RecordingStreamWriter();
            var context = new RegistrationContext(cancellation.Token);
            context.Headers.Add("party-snapshot-v1", "1");
            Task registration = service.RegisterParty(new PartyRegister { CustomerGuid = kick.CustomerGuid, UserName = removedName }, stream, context);

            try
            {
                ClientInfo client = PartyService._partyClients[removedName];
                Assert.NotNull(client.Roster);
                Assert.Equal(PartyAction.MessageTypeInitialRestore, Assert.Single(stream.Messages).PartyAction);
                stream.Messages.Clear();

                await service.SendPartyMsg(kick, new TestServerCallContext());

                if (persistentFailure)
                {
                    await registration.WaitAsync(TimeSpan.FromSeconds(2));
                    Assert.False(PartyService._partyClients.ContainsKey(removedName));
                    Assert.Empty(stream.Messages);
                    Assert.Equal(4, reads);
                }
                else
                {
                    Assert.Equal(PartyAction.MessageTypeLeave, Assert.Single(stream.Messages).PartyAction);
                    Assert.False(registration.IsCompleted);
                    Assert.Equal(3, reads);
                }
                Assert.Null(client.Roster);
            }
            finally
            {
                cancellation.Cancel();
                await registration;
            }
        }

        private sealed class RegistrationContext(CancellationToken token) : TestServerCallContext
        {
            protected override CancellationToken CancellationTokenCore => token;
        }

        [Theory]
        [InlineData(PartyAction.MessageTypeKick, false)]
        [InlineData(PartyAction.MessageTypeLeave, false)]
        [InlineData(PartyAction.MessageTypeKick, true)]
        [InlineData(PartyAction.MessageTypeLeave, true)]
        public async Task RemovedMembersStreamFailsOrStalls_SurvivorsStillReceiveRoster(PartyAction action, bool stalls)
        {
            using PartySessionAuthTests.SessionAuthFlag flag = new PartySessionAuthTests.SessionAuthFlag(false);
            using CancellationTokenSource cancellation = new CancellationTokenSource();
            string suffix = Guid.NewGuid().ToString("N");
            string leaderName = "Leader" + suffix;
            string survivorName = "Survivor" + suffix;
            string removedName = "Removed" + suffix;
            string partyGuid = Guid.NewGuid().ToString();

            PartyToSend remaining = new PartyToSend
            {
                CustomerGuid = CustomerGuid.ToString(),
                PartyInfo = new PartyInfo { PartyGuid = partyGuid }
            };
            remaining.PartyMembers.Add(new PartyMemberInfo { CharName = leaderName, PartyLeader = true });
            remaining.PartyMembers.Add(new PartyMemberInfo { CharName = survivorName });

            ICharactersRepository characters = FakeRepository.Create<ICharactersRepository>((method, args) =>
            {
                if (method.Name == nameof(ICharactersRepository.GetInitialPartySettings))
                {
                    // No initial write on a legacy stream, so the removal is the first write.
                    return Task.FromResult(new PartyToSend());
                }
                Assert.Equal(nameof(ICharactersRepository.LeaveParty), method.Name);
                return Task.FromResult(remaining.Clone());
            });
            IUsersRepository users = FakeRepository.Create<IUsersRepository>((method, args) => throw new NotSupportedException());
            PartyService service = new PartyService(characters, users, new HeaderCustomerGUID(), NullLogger<PartyService>.Instance);

            RecordingStreamWriter leaderStream = new RecordingStreamWriter();
            RecordingStreamWriter survivorStream = new RecordingStreamWriter();
            ClientInfo leader = Register(leaderName, leaderStream);
            ClientInfo survivor = Register(survivorName, survivorStream);
            FailingStreamWriter removedStream = new FailingStreamWriter(stalls);
            Task registration = service.RegisterParty(
                new PartyRegister { CustomerGuid = CustomerGuid.ToString(), UserName = removedName },
                removedStream, new RegistrationContext(cancellation.Token));

            PartyToSend request = new PartyToSend
            {
                CustomerGuid = CustomerGuid.ToString(),
                PartyAction = action,
                PartyInfo = new PartyInfo { PartyGuid = partyGuid }
            };
            if (action == PartyAction.MessageTypeKick)
            {
                request.PartyMembers.Add(new PartyMemberInfo { CharName = leaderName, PartyLeader = true });
            }
            request.PartyMembers.Add(new PartyMemberInfo { CharName = removedName });

            try
            {
                await service.SendPartyMsg(request, new TestServerCallContext()).WaitAsync(TimeSpan.FromSeconds(8));

                foreach (RecordingStreamWriter stream in new[] { leaderStream, survivorStream })
                {
                    PartyToSend update = Assert.Single(stream.Messages);
                    Assert.Equal(partyGuid, update.PartyInfo.PartyGuid);
                    Assert.Equal(new[] { leaderName, survivorName }, Names(update));
                }
                Assert.Equal(action, Assert.Single(removedStream.Messages).PartyAction);
                if (stalls)
                {
                    await registration.WaitAsync(TimeSpan.FromSeconds(2));
                    Assert.False(PartyService._partyClients.ContainsKey(removedName));
                }
            }
            finally
            {
                Unregister(leaderName, leader);
                Unregister(survivorName, survivor);
                cancellation.Cancel();
                await registration.WaitAsync(TimeSpan.FromSeconds(2));
            }
        }

        [Fact]
        public async Task Broadcast_WaitingForSnapshotOrRosterRead_EndsStalledRegistrations()
        {
            using PartySessionAuthTests.SessionAuthFlag flag = new PartySessionAuthTests.SessionAuthFlag(false);
            using CancellationTokenSource cancellation = new();
            string snapshotName = "Snapshot" + Guid.NewGuid().ToString("N");
            string refreshName = "Refresh" + Guid.NewGuid().ToString("N");
            int refreshReads = 0;
            ICharactersRepository characters = FakeRepository.Create<ICharactersRepository>((method, args) =>
            {
                Assert.Equal(nameof(ICharactersRepository.GetInitialPartySettings), method.Name);
                if ((string)args[1] == refreshName && ++refreshReads > 1)
                {
                    return new TaskCompletionSource<PartyToSend>().Task;
                }
                return Task.FromResult(new PartyToSend());
            });
            PartyService service = new PartyService(characters, null, new HeaderCustomerGUID(), NullLogger<PartyService>.Instance);
            Task RegisterSnapshot(string name, IServerStreamWriter<PartyToSend> stream)
            {
                var context = new RegistrationContext(cancellation.Token);
                context.Headers.Add("party-snapshot-v1", "1");
                return service.RegisterParty(new PartyRegister { CustomerGuid = CustomerGuid.ToString(), UserName = name }, stream, context);
            }

            FailingStreamWriter snapshot = new(stalls: true);
            RecordingStreamWriter refresh = new();
            Task registrations = Task.WhenAll(RegisterSnapshot(snapshotName, snapshot), RegisterSnapshot(refreshName, refresh));
            try
            {
                PartyToSend update = new() { CustomerGuid = CustomerGuid.ToString(), PartyAction = PartyAction.MessageTypeAdd };
                update.PartyMembers.Add(new PartyMemberInfo { CharName = snapshotName });
                update.PartyMembers.Add(new PartyMemberInfo { CharName = refreshName });
                await PartyService.BroadcastPartyUpdate(update.PartyMembers, update).WaitAsync(TimeSpan.FromSeconds(8));
                await registrations.WaitAsync(TimeSpan.FromSeconds(2));

                Assert.Equal(PartyAction.MessageTypeInitialRestore, Assert.Single(snapshot.Messages).PartyAction);
                Assert.Equal(PartyAction.MessageTypeInitialRestore, Assert.Single(refresh.Messages).PartyAction);
                Assert.Equal(2, refreshReads);
                Assert.False(PartyService._partyClients.ContainsKey(snapshotName));
                Assert.False(PartyService._partyClients.ContainsKey(refreshName));
            }
            finally
            {
                cancellation.Cancel();
                await registrations.WaitAsync(TimeSpan.FromSeconds(2));
            }
        }

        // The database resolves a kick target by GUID or name, so the request can name a member who stays
        // in the party while the GUID removes someone else. That member's stream is then in both recipient
        // groups; a stream without snapshot support forwards both messages as sent, so the authoritative
        // roster must be the one that arrives last.
        [Fact]
        public async Task KickTargetNameStillInParty_LegacyStreamEndsOnSurvivorRoster()
        {
            using PartySessionAuthTests.SessionAuthFlag flag = new PartySessionAuthTests.SessionAuthFlag(false);
            string suffix = Guid.NewGuid().ToString("N");
            string leaderName = "Leader" + suffix;
            string survivorName = "Survivor" + suffix;
            string partyGuid = Guid.NewGuid().ToString();

            PartyToSend remaining = new PartyToSend
            {
                CustomerGuid = CustomerGuid.ToString(),
                PartyInfo = new PartyInfo { PartyGuid = partyGuid }
            };
            remaining.PartyMembers.Add(new PartyMemberInfo { CharName = leaderName, PartyLeader = true });
            remaining.PartyMembers.Add(new PartyMemberInfo { CharName = survivorName });

            ICharactersRepository characters = FakeRepository.Create<ICharactersRepository>((method, args) =>
            {
                Assert.Equal(nameof(ICharactersRepository.LeaveParty), method.Name);
                return Task.FromResult(remaining.Clone());
            });
            IUsersRepository users = FakeRepository.Create<IUsersRepository>((method, args) => throw new NotSupportedException());
            PartyService service = new PartyService(characters, users, new HeaderCustomerGUID(), NullLogger<PartyService>.Instance);

            RecordingStreamWriter survivorStream = new RecordingStreamWriter();
            ClientInfo survivor = Register(survivorName, survivorStream);

            PartyToSend request = new PartyToSend
            {
                CustomerGuid = CustomerGuid.ToString(),
                PartyAction = PartyAction.MessageTypeKick,
                PartyInfo = new PartyInfo { PartyGuid = partyGuid }
            };
            request.PartyMembers.Add(new PartyMemberInfo { CharName = leaderName, PartyLeader = true });
            request.PartyMembers.Add(new PartyMemberInfo { CharName = survivorName, CharGuid = Guid.NewGuid().ToString() });

            try
            {
                await service.SendPartyMsg(request, new TestServerCallContext());

                Assert.Equal(2, survivorStream.Messages.Count);
                PartyToSend last = survivorStream.Messages[^1];
                Assert.Equal(partyGuid, last.PartyInfo?.PartyGuid);
                Assert.Equal(new[] { leaderName, survivorName }, Names(last));
            }
            finally
            {
                Unregister(survivorName, survivor);
            }
        }

        private static ClientInfo Register(string name, IServerStreamWriter<PartyToSend> stream)
        {
            ClientInfo client = new ClientInfo { Id = name, UserName = name, ServerStreamWriter = stream };
            Assert.True(client.TryFinishSnapshot());
            client.ReleaseSnapshotWriter();
            Assert.True(PartyService._partyClients.TryAdd(name, client));
            return client;
        }

        private static void Unregister(string name, ClientInfo client)
        {
            ((ICollection<KeyValuePair<string, ClientInfo>>)PartyService._partyClients).Remove(new(name, client));
        }

        private static List<string> Names(PartyToSend party)
        {
            List<string> names = new List<string>();
            foreach (PartyMemberInfo member in party.PartyMembers)
            {
                names.Add(member.CharName);
            }
            return names;
        }

        private sealed class RecordingStreamWriter : IServerStreamWriter<PartyToSend>
        {
            public List<PartyToSend> Messages { get; } = new List<PartyToSend>();
            public WriteOptions WriteOptions { get; set; }

            public Task WriteAsync(PartyToSend message)
            {
                lock (Messages)
                {
                    Messages.Add(message.Clone());
                }
                return Task.CompletedTask;
            }
        }

        private sealed class FailingStreamWriter(bool stalls) : IServerStreamWriter<PartyToSend>
        {
            public List<PartyToSend> Messages { get; } = new();
            public WriteOptions WriteOptions { get; set; }

            public Task WriteAsync(PartyToSend message)
            {
                Messages.Add(message);
                return stalls
                    ? new TaskCompletionSource().Task
                    : Task.FromException(new InvalidOperationException("Can't write the message because the request is complete."));
            }
        }
    }
}
