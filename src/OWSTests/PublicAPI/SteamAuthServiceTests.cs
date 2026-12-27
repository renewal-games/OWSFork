using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OWSPublicAPI.Options;
using OWSPublicAPI.Services;
using Xunit;

namespace OWSTests.PublicAPI
{
    public class SteamAuthServiceTests
    {
        [Theory]
        [InlineData(5120)]
        [InlineData(8192)]
        public async Task SendsHexTicketUnchanged(int length)
        {
            var handler = new SteamHandler();
            using var client = new HttpClient(handler);
            string ticket = "0a" + new string('F', length - 2);

            var result = await Service(client).ValidateAuthTicket(ticket);

            Assert.True(result.IsValid);
            Assert.Contains("&ticket=" + ticket + "&", handler.RequestUri.Query);
        }

        [Theory]
        [InlineData(8194, 'a')]
        [InlineData(5120, 'g')]
        [InlineData(5119, 'F')]
        public async Task RejectsOversizedOrMalformedTicketWithoutHttp(int length, char last)
        {
            var handler = new SteamHandler();
            using var client = new HttpClient(handler);

            var result = await Service(client).ValidateAuthTicket(new string('0', length - 1) + last);

            Assert.False(result.IsValid);
            Assert.Equal("Steam ticket rejected", result.ErrorMessage);
            Assert.Null(handler.RequestUri);
        }

        private static SteamAuthService Service(HttpClient client)
        {
            var (factory, fake) = Fake<IHttpClientFactory>.Create();
            fake.Handlers["CreateClient"] = _ => client;
            var options = new OptionsWrapper<SteamOptions>(new SteamOptions { WebApiKey = "test", AppId = "1" });
            return new SteamAuthService(factory, options, NullLogger<SteamAuthService>.Instance);
        }

        private sealed class SteamHandler : HttpMessageHandler
        {
            public Uri RequestUri { get; private set; }

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                RequestUri = request.RequestUri;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"response":{"params":{"result":"OK","steamid":"1"}}}""")
                });
            }
        }
    }
}
