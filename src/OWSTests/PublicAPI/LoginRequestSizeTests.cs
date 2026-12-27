using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using OWSShared.Middleware;
using Xunit;

namespace OWSTests.PublicAPI
{
    [Collection(OWSTests.CharacterPersistence.ServiceHostEnvironmentCollection.Name)]
    public class LoginRequestSizeTests
    {
        [Theory]
        [InlineData("LoginAndCreateSession")]
        [InlineData("SteamLoginAndCreateSession")]
        [InlineData("ExternalLoginAndCreateSession")]
        public async Task KestrelRejectsBodiesOver32KiBBeforeAction(string route)
        {
            const string backend = "OWSStorageConfig__OWSDBBackend";
            string previousBackend = Environment.GetEnvironmentVariable(backend);
            string[] previousPrefixes = StoreCustomerGUIDMiddleware.AnonymousPathPrefixes;
            try
            {
                Environment.SetEnvironmentVariable(backend, "postgres");
                await using var factory = new WebApplicationFactory<OWSPublicAPI.Startup>()
                    .WithWebHostBuilder(builder => builder.ConfigureServices(services =>
                        services.Configure<MvcOptions>(options => options.Filters.Add(new StopBeforeLogin()))));
                factory.UseKestrel(0);
                using var client = factory.CreateClient();
                client.DefaultRequestHeaders.Add("X-CustomerGUID", Guid.NewGuid().ToString());

                async Task<HttpStatusCode> Post(int bytes)
                {
                    using var body = new StringContent("{}".PadRight(bytes), Encoding.UTF8, "application/json");
                    using var response = await client.PostAsync("/api/Users/" + route, body);
                    return response.StatusCode;
                }

                Assert.Equal(HttpStatusCode.NoContent, await Post(32768));
                Assert.Equal(HttpStatusCode.RequestEntityTooLarge, await Post(32769));
            }
            finally
            {
                Environment.SetEnvironmentVariable(backend, previousBackend);
                StoreCustomerGUIDMiddleware.AnonymousPathPrefixes = previousPrefixes;
            }
        }

        // Mark successful model binding without running a login against a database or Steam.
        private sealed class StopBeforeLogin : ActionFilterAttribute
        {
            public override void OnActionExecuting(ActionExecutingContext context) => context.Result = new NoContentResult();
        }
    }
}
