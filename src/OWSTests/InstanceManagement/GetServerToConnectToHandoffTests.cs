using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using OWSData.Models.StoredProcs;
using OWSData.Repositories.Interfaces;
using OWSInstanceManagement.Requests.Instance;
using OWSShared.Implementations;
using OWSShared.Options;
using Xunit;
using static OWSTests.PublicAPI.GetServerToConnectToRequestTests;

namespace OWSTests.InstanceManagement
{
    /// <summary>
    /// The handoff refuses a destination that a shutdown deleted after the last readiness poll. The join must then fail
    /// like a timeout, releasing only the destination reservation, instead of escaping as an HTTP 500.
    /// </summary>
    public class GetServerToConnectToHandoffTests
    {
        private const int DestinationInstanceID = 42;

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ReadyInstance_HandoffOutcomeDecidesTheJoin(bool handoffSucceeds)
        {
            int? handedOff = null, released = null, removedUnstarted = null;
            ICharactersRepository characters = Stub<ICharactersRepository>.Create(new()
            {
                [nameof(ICharactersRepository.JoinMapByCharName)] = _ => Task.FromResult(new JoinMapByCharName
                {
                    Success = true, ZoneName = "ZoneA", WorldServerID = 1, MapInstanceID = DestinationInstanceID, MapInstanceStatus = 2, Port = 7778
                }),
                [nameof(ICharactersRepository.AddCharacterToMapInstanceByCharName)] = args =>
                {
                    handedOff = (int)args[2];
                    return Task.FromResult(handoffSucceeds);
                },
                [nameof(ICharactersRepository.ReleaseCharacterMapReservation)] = args =>
                {
                    released = (int)args[2];
                    return Task.CompletedTask;
                },
                [nameof(ICharactersRepository.RemoveUnstartedMapInstance)] = args =>
                {
                    removedUnstarted = (int)args[1];
                    return Task.FromResult(true);
                }
            });

            var request = new GetServerToConnectToRequest { CharacterName = "Hero", ZoneName = "ZoneA" };
            request.SetData(Microsoft.Extensions.Options.Options.Create(new RabbitMQOptions()), characters,
                new HeaderCustomerGUID { CustomerGUID = Guid.NewGuid() });

            JoinMapByCharName result = Assert.IsType<JoinMapByCharName>(Assert.IsType<OkObjectResult>(await request.Handle()).Value);

            Assert.Equal(DestinationInstanceID, handedOff);
            Assert.Equal(handoffSucceeds, result.Success);
            Assert.Null(removedUnstarted);
            if (handoffSucceeds)
            {
                Assert.Null(released);
            }
            else
            {
                Assert.Equal(DestinationInstanceID, released);
                Assert.Equal("GetServerToConnectTo: The zone server stopped accepting players before the character joined it.", result.ErrorMessage);
            }
        }
    }
}
