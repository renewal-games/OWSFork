using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using OWSPublicAPI.Requests.Users;
using OWSShared.Middleware;
using Xunit;

namespace OWSTests.PublicAPI
{
    [Collection(OWSTests.CharacterPersistence.ServiceHostEnvironmentCollection.Name)]
    public class GetUserSessionRouteTests
    {
        [Fact]
        public async Task SessionGuidBindsFromTheBodyAndStillFromTheQuery()
        {
            const string backend = "OWSStorageConfig__OWSDBBackend";
            string previousBackend = Environment.GetEnvironmentVariable(backend);
            string[] previousPrefixes = StoreCustomerGUIDMiddleware.AnonymousPathPrefixes;
            try
            {
                Environment.SetEnvironmentVariable(backend, "postgres");
                var capture = new CaptureSessionRequest();
                await using var factory = new WebApplicationFactory<OWSPublicAPI.Startup>()
                    .WithWebHostBuilder(builder => builder.ConfigureServices(services =>
                        services.Configure<MvcOptions>(options => options.Filters.Add(capture))));
                using var client = factory.CreateClient();
                client.DefaultRequestHeaders.Add("X-CustomerGUID", Guid.NewGuid().ToString());

                Guid sent = Guid.NewGuid();
                using var body = new StringContent("{\"UserSessionGUID\":\"" + sent + "\"}", Encoding.UTF8, "application/json");
                using var posted = await client.PostAsync("/api/Users/GetUserSession", body);
                Assert.Equal(HttpStatusCode.NoContent, posted.StatusCode);
                Assert.Equal(sent, capture.Seen);

                Guid queried = Guid.NewGuid();
                using var got = await client.GetAsync("/api/Users/GetUserSession?UserSessionGUID=" + queried);
                Assert.Equal(HttpStatusCode.NoContent, got.StatusCode);
                Assert.Equal(queried, capture.Seen);
            }
            finally
            {
                Environment.SetEnvironmentVariable(backend, previousBackend);
                StoreCustomerGUIDMiddleware.AnonymousPathPrefixes = previousPrefixes;
            }
        }

        // Records what model binding produced, without reading a session from a database.
        private sealed class CaptureSessionRequest : ActionFilterAttribute
        {
            public Guid Seen;

            public override void OnActionExecuting(ActionExecutingContext context)
            {
                Seen = ((GetUserSessionRequest)context.ActionArguments["request"]).UserSessionGUID;
                context.Result = new NoContentResult();
            }
        }
    }
}
