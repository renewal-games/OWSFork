using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using OWSData.Models.Composites;
using OWSData.Models.StoredProcs;
using OWSData.Repositories.Interfaces;
using OWSPublicAPI.Requests.Users;
using OWSShared.Implementations;
using Xunit;

namespace OWSTests.PublicAPI
{
    public class SetSelectedCharacterAndGetUserSessionRequestTests
    {
        [Fact]
        public async Task FailedSelectionReturnsErrorWithoutReadingSession()
        {
            var (users, fake) = Fake<IUsersRepository>.Create();
            fake.Handlers[nameof(IUsersRepository.UserSessionSetSelectedCharacter)] = _ =>
                Task.FromResult(new SuccessAndErrorMessage { Success = false, ErrorMessage = "Simulated database error" });
            fake.Handlers[nameof(IUsersRepository.GetUserSession)] = _ =>
                Task.FromResult(new GetUserSession { SelectedCharacterName = "Previous" });

            var request = new SetSelectedCharacterAndGetUserSessionRequest
            {
                UserSessionGUID = Guid.NewGuid(),
                SelectedCharacterName = "Requested"
            };
            request.SetData(users, new HeaderCustomerGUID { CustomerGUID = Guid.NewGuid() });

            var failure = Assert.IsType<BadRequestObjectResult>(await request.Handle());
            var body = Assert.IsType<SuccessAndErrorMessage>(failure.Value);
            Assert.False(body.Success);
            Assert.Equal("Could not select the character for this user session.", body.ErrorMessage);
            Assert.Equal(nameof(IUsersRepository.UserSessionSetSelectedCharacter), Assert.Single(fake.Calls).Method);
        }
    }
}
