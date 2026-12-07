using System;
using System.Collections.Generic;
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
    /// A zone server reports its member's live state; the party service relays it, without a database read,
    /// to the other members of the roster the sender's stream last received.
    /// </summary>
    [Collection(SessionAuthEnvironmentCollection.Name)]
    public class PartyMemberStatusRelayTests
    {
        private static readonly Guid CustomerGuid = Guid.NewGuid();

        [Fact]
        public async Task StatusFromMember_ReachesOtherMembersOnly()
        {
            using PartySessionAuthTests.SessionAuthFlag flag = new PartySessionAuthTests.SessionAuthFlag(false);
            string suffix = Guid.NewGuid().ToString("N");
            string senderName = "Sender" + suffix;
            string mateName = "Mate" + suffix;
            string strangerName = "Stranger" + suffix;
            string partyGuid = Guid.NewGuid().ToString();
            PartyService service = CreateService();

            RecordingStreamWriter senderStream = new RecordingStreamWriter();
            RecordingStreamWriter mateStream = new RecordingStreamWriter();
            RecordingStreamWriter strangerStream = new RecordingStreamWriter();
            ClientInfo sender = Register(senderName, senderStream, Roster(partyGuid, senderName, mateName));
            ClientInfo mate = Register(mateName, mateStream, Roster(partyGuid, senderName, mateName));
            ClientInfo stranger = Register(strangerName, strangerStream, null);

            try
            {
                await service.SendPartyMsg(StatusRequest(partyGuid, senderName.ToUpperInvariant()), StatusContext(sender));

                PartyToSend relayed = Assert.Single(mateStream.Messages);
                Assert.Equal(PartyAction.MessageTypeMemberStatus, relayed.PartyAction);
                Assert.Equal(partyGuid, relayed.PartyInfo.PartyGuid);
                PartyMemberInfo member = Assert.Single(relayed.PartyMembers);
                Assert.Equal(senderName, member.CharName);
                Assert.Equal(42, member.Status.Health);
                Assert.Equal("L_MVP_2", member.Status.MapName);
                Assert.Equal(1765000000123L, member.Status.SentUnixMs);
                Assert.Empty(senderStream.Messages);
                Assert.Empty(strangerStream.Messages);
            }
            finally
            {
                Unregister(senderName, sender);
                Unregister(mateName, mate);
                Unregister(strangerName, stranger);
            }
        }

        [Fact]
        public async Task StatusForAnotherParty_IsDropped()
        {
            using PartySessionAuthTests.SessionAuthFlag flag = new PartySessionAuthTests.SessionAuthFlag(false);
            string suffix = Guid.NewGuid().ToString("N");
            string senderName = "Sender" + suffix;
            string mateName = "Mate" + suffix;
            string partyGuid = Guid.NewGuid().ToString();
            PartyService service = CreateService();

            RecordingStreamWriter mateStream = new RecordingStreamWriter();
            ClientInfo sender = Register(senderName, new RecordingStreamWriter(), Roster(partyGuid, senderName, mateName));
            ClientInfo mate = Register(mateName, mateStream, Roster(partyGuid, senderName, mateName));

            try
            {
                await service.SendPartyMsg(StatusRequest(Guid.NewGuid().ToString(), senderName), StatusContext(sender));
                Assert.Empty(mateStream.Messages);
            }
            finally
            {
                Unregister(senderName, sender);
                Unregister(mateName, mate);
            }
        }

        [Fact]
        public async Task StatusFromReplacedRegistration_IsDropped()
        {
            using PartySessionAuthTests.SessionAuthFlag flag = new PartySessionAuthTests.SessionAuthFlag(false);
            string suffix = Guid.NewGuid().ToString("N");
            string senderName = "Sender" + suffix;
            string mateName = "Mate" + suffix;
            string partyGuid = Guid.NewGuid().ToString();
            PartyService service = CreateService();

            RecordingStreamWriter mateStream = new RecordingStreamWriter();
            ClientInfo oldZone = Register(senderName, new RecordingStreamWriter(), Roster(partyGuid, senderName, mateName));
            ClientInfo mate = Register(mateName, mateStream, Roster(partyGuid, senderName, mateName));
            Unregister(senderName, oldZone);
            ClientInfo newZone = Register(senderName, new RecordingStreamWriter(), Roster(partyGuid, senderName, mateName));

            try
            {
                await service.SendPartyMsg(StatusRequest(partyGuid, senderName), StatusContext(oldZone));
                Assert.Empty(mateStream.Messages);

                await service.SendPartyMsg(StatusRequest(partyGuid, senderName), StatusContext(newZone));
                Assert.Single(mateStream.Messages);
            }
            finally
            {
                Unregister(senderName, newZone);
                Unregister(mateName, mate);
            }
        }

        [Fact]
        public async Task StatusWithoutRegistration_IsInvalidArgument()
        {
            using PartySessionAuthTests.SessionAuthFlag flag = new PartySessionAuthTests.SessionAuthFlag(false);
            PartyToSend request = StatusRequest(Guid.NewGuid().ToString(), "Sender" + Guid.NewGuid().ToString("N"));

            RpcException ex = await Assert.ThrowsAsync<RpcException>(() => CreateService().SendPartyMsg(request, new TestServerCallContext()));
            Assert.Equal(StatusCode.InvalidArgument, ex.StatusCode);
        }

        [Fact]
        public async Task StatusWithoutStatusField_IsInvalidArgument()
        {
            using PartySessionAuthTests.SessionAuthFlag flag = new PartySessionAuthTests.SessionAuthFlag(false);
            PartyToSend request = StatusRequest(Guid.NewGuid().ToString(), "Sender" + Guid.NewGuid().ToString("N"));
            request.PartyMembers[0].Status = null;

            RpcException ex = await Assert.ThrowsAsync<RpcException>(() => CreateService().SendPartyMsg(request, new TestServerCallContext()));
            Assert.Equal(StatusCode.InvalidArgument, ex.StatusCode);
        }

        [Fact]
        public async Task RosterUpdateWrite_RefreshesAndClearsTheRelayRoster()
        {
            string partyGuid = Guid.NewGuid().ToString();
            PartyToSend current = Roster(partyGuid, "A", "B");
            ClientInfo client = new ClientInfo
            {
                Id = "A",
                UserName = "A",
                ServerStreamWriter = new RecordingStreamWriter(),
                ReadCurrentRoster = () => Task.FromResult(current?.Clone())
            };
            Assert.True(client.TryFinishSnapshot());
            client.ReleaseSnapshotWriter();

            await client.WriteAsync(new PartyToSend { CustomerGuid = CustomerGuid.ToString(), PartyAction = PartyAction.MessageTypeAdd, PartyInfo = new PartyInfo { PartyGuid = partyGuid } }, rosterUpdate: true);
            Assert.Equal(2, client.Roster.PartyMembers.Count);

            current = null;
            await client.WriteAsync(new PartyToSend { CustomerGuid = CustomerGuid.ToString(), PartyAction = PartyAction.MessageTypeKick, PartyInfo = new PartyInfo { PartyGuid = partyGuid } }, rosterUpdate: true);
            Assert.Null(client.Roster);
        }

        private static PartyService CreateService()
        {
            ICharactersRepository characters = FakeRepository.Create<ICharactersRepository>((method, args) => throw new NotSupportedException(method.Name));
            IUsersRepository users = FakeRepository.Create<IUsersRepository>((method, args) => throw new NotSupportedException(method.Name));
            return new PartyService(characters, users, new HeaderCustomerGUID(), NullLogger<PartyService>.Instance);
        }

        private static PartyToSend Roster(string partyGuid, params string[] names)
        {
            PartyToSend roster = new PartyToSend { CustomerGuid = CustomerGuid.ToString(), PartyInfo = new PartyInfo { PartyGuid = partyGuid } };
            foreach (string name in names)
            {
                roster.PartyMembers.Add(new PartyMemberInfo { CharName = name });
            }
            return roster;
        }

        private static PartyToSend StatusRequest(string partyGuid, string senderName)
        {
            PartyToSend request = new PartyToSend
            {
                CustomerGuid = CustomerGuid.ToString(),
                PartyAction = PartyAction.MessageTypeMemberStatus,
                PartyInfo = new PartyInfo { PartyGuid = partyGuid }
            };
            request.PartyMembers.Add(new PartyMemberInfo
            {
                CharName = senderName,
                Status = new PartyMemberStatus { Health = 42, MaxHealth = 100, MapName = "L_MVP_2", X = 1f, Y = 2f, Z = 3f, SentUnixMs = 1765000000123L }
            });
            return request;
        }

        private static ClientInfo Register(string name, IServerStreamWriter<PartyToSend> stream, PartyToSend roster)
        {
            ClientInfo client = new ClientInfo { Id = name, UserName = name, ServerStreamWriter = stream, Registration = Guid.NewGuid() };
            client.SetRoster(roster);
            Assert.True(client.TryFinishSnapshot());
            client.ReleaseSnapshotWriter();
            Assert.True(PartyService._partyClients.TryAdd(name, client));
            return client;
        }

        private static TestServerCallContext StatusContext(ClientInfo sender)
        {
            TestServerCallContext context = new TestServerCallContext();
            context.Headers.Add("party-mutation-registration", sender.Registration.Value.ToString());
            return context;
        }

        private static void Unregister(string name, ClientInfo client)
        {
            ((ICollection<KeyValuePair<string, ClientInfo>>)PartyService._partyClients).Remove(new(name, client));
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
    }
}
