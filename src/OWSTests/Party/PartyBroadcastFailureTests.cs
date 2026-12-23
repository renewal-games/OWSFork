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
        [InlineData(PartyAction.MessageTypeKick)]
        [InlineData(PartyAction.MessageTypeLeave)]
        public async Task RemovedMembersStreamFails_SurvivorsStillReceiveRoster(PartyAction action)
        {
            using PartySessionAuthTests.SessionAuthFlag flag = new PartySessionAuthTests.SessionAuthFlag(false);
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
                Assert.Equal(nameof(ICharactersRepository.LeaveParty), method.Name);
                return Task.FromResult(remaining.Clone());
            });
            IUsersRepository users = FakeRepository.Create<IUsersRepository>((method, args) => throw new NotSupportedException());
            PartyService service = new PartyService(characters, users, new HeaderCustomerGUID(), NullLogger<PartyService>.Instance);

            RecordingStreamWriter leaderStream = new RecordingStreamWriter();
            RecordingStreamWriter survivorStream = new RecordingStreamWriter();
            ClientInfo leader = Register(leaderName, leaderStream);
            ClientInfo survivor = Register(survivorName, survivorStream);
            ClientInfo removed = Register(removedName, new FailingStreamWriter());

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
                await service.SendPartyMsg(request, new TestServerCallContext());

                foreach (RecordingStreamWriter stream in new[] { leaderStream, survivorStream })
                {
                    PartyToSend update = Assert.Single(stream.Messages);
                    Assert.Equal(partyGuid, update.PartyInfo.PartyGuid);
                    Assert.Equal(new[] { leaderName, survivorName }, Names(update));
                }
            }
            finally
            {
                Unregister(leaderName, leader);
                Unregister(survivorName, survivor);
                Unregister(removedName, removed);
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

        // A stream whose call has ended: gRPC refuses the write.
        private sealed class FailingStreamWriter : IServerStreamWriter<PartyToSend>
        {
            public WriteOptions WriteOptions { get; set; }

            public Task WriteAsync(PartyToSend message)
            {
                return Task.FromException(new InvalidOperationException("Can't write the message because the request is complete."));
            }
        }
    }
}
