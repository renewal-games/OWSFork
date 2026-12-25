using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using OWSData.Models.Composites;
using OWSPublicAPI.DTOs;
using OWSPublicAPI.Requests.Users;
using OWSShared.Implementations;
using Xunit;

namespace OWSTests.PublicAPI
{
    public class CharacterNameValidationTests
    {
        private readonly DefaultPublicAPIInputValidation _validation = new();
        private readonly HeaderCustomerGUID _customer = new() { CustomerGUID = Guid.NewGuid() };

        [Theory]
        [InlineData(" Alice")]
        [InlineData("Alice ")]
        [InlineData("\tAlice")]
        [InlineData("Alice\r\n")]
        [InlineData("Alice\u00a0")]
        public void RejectsEdgeWhitespace(string name)
        {
            Assert.NotEmpty(_validation.ValidateCharacterName(name));
        }

        [Fact]
        public void AllowsInternalSpaces()
        {
            Assert.Empty(_validation.ValidateCharacterName("Alice Smith"));
        }

        // No repositories are supplied. Both handlers must reject the name before any lookup or insert.
        [Fact]
        public async Task CreateCharacter_RejectsTrailingNewline()
        {
            var request = new CreateCharacterRequest
            {
                UserSessionGUID = Guid.NewGuid(), CharacterName = "Alice\n", ClassName = "Warrior", InitialPersistentData = "{}"
            };
            request.SetData(null, _validation, _customer);

            var response = Assert.IsType<OkObjectResult>(await request.Handle());
            var result = Assert.IsType<CreateCharacter>(response.Value);
            Assert.False(result.Success);
            Assert.NotEmpty(result.ErrorMessage);
        }

        [Fact]
        public async Task CreateWithDefaultValues_RejectsTrailingNewline()
        {
            var dto = new CreateCharacterUsingDefaultCharacterValuesDTO
            {
                UserSessionGUID = Guid.NewGuid(), CharacterName = "Alice\n", DefaultSetName = "Default"
            };
            var request = new CreateCharacterUsingDefaultCharacterValuesRequest(dto, null, null, _validation, _customer);

            var result = await request.Handle();
            Assert.False(result.Success);
            Assert.NotEmpty(result.ErrorMessage);
        }
    }
}
