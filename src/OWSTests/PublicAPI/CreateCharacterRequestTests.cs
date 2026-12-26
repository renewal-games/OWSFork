using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using OWSData.Models.Composites;
using OWSData.Repositories.Interfaces;
using OWSPublicAPI.Requests.Users;
using OWSShared.Implementations;
using OWSTests.Party;
using Xunit;

namespace OWSTests.PublicAPI
{
    public class CreateCharacterRequestTests
    {
        private readonly List<string> savedData = new();

        [Theory]
        [InlineData(32)]
        [InlineData(16384)]
        public async Task WithinLimit_PassesDataToRepository(int length)
        {
            string data = JsonOfLength(length);
            CreateCharacter result = await Handle(data);

            Assert.True(result.Success);
            using JsonDocument saved = JsonDocument.Parse(Assert.Single(savedData));
            using JsonDocument submitted = JsonDocument.Parse(data);
            Assert.Equal(submitted.RootElement.GetProperty("sprite").GetString(), saved.RootElement.GetProperty("sprite").GetString());
            Assert.True(saved.RootElement.GetProperty("bIsNewCharacter").GetBoolean());
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task OverLimit_RejectsBeforeParsingOrSaving(bool validJson)
        {
            string data = validJson ? JsonOfLength(16385) : new string('x', 16385);
            CreateCharacter result = await Handle(data);

            Assert.False(result.Success);
            Assert.Equal("InitialPersistentData must be at most 16384 characters.", result.ErrorMessage);
            Assert.Empty(savedData);
        }

        private static string JsonOfLength(int length)
        {
            const string prefix = "{\"sprite\":\"";
            const string suffix = "\"}";
            return prefix + new string('x', length - prefix.Length - suffix.Length) + suffix;
        }

        private async Task<CreateCharacter> Handle(string data)
        {
            var users = FakeRepository.Create<IUsersRepository>((method, args) =>
            {
                Assert.Equal(nameof(IUsersRepository.CreateSamsaraCharacter), method.Name);
                savedData.Add((string)args[4]);
                return Task.FromResult(new CreateCharacter { Success = true });
            });
            var request = new CreateCharacterRequest
            {
                UserSessionGUID = Guid.NewGuid(),
                CharacterName = "Hero",
                ClassName = "Warrior",
                InitialPersistentData = data
            };
            request.SetData(users, new DefaultPublicAPIInputValidation(), new HeaderCustomerGUID { CustomerGUID = Guid.NewGuid() });

            var response = Assert.IsType<OkObjectResult>(await request.Handle());
            return Assert.IsType<CreateCharacter>(response.Value);
        }
    }
}
