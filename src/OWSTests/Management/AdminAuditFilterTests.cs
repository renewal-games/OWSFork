using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using OWSData.Models.Composites;
using OWSData.Repositories.Interfaces;
using OWSManagement.Filters;
using OWSShared.Interfaces;
using SimpleInjector;
using Xunit;

namespace OWSTests.Management
{
    // The outcome AdminAuditFilter writes on the admin_change row for each kind of action result.
    public class AdminAuditFilterTests
    {
        [Fact]
        public async Task ForbidFromInsideTheAction_IsRecordedAsHttp403()
        {
            Assert.Equal("http 403", await RecordedOutcome(new ForbidResult()));
        }

        [Fact]
        public async Task RefusedShopClose_IsRecordedAsRefusedWithItsReasonCode()
        {
            var result = new ObjectResult(new PlayerShopResult { Success = false, ReasonCode = "unknown_shop" });

            Assert.Equal("refused: unknown_shop", await RecordedOutcome(result));
        }

        [Fact]
        public async Task SuccessfulShopClose_IsRecordedAsOk()
        {
            var result = new ObjectResult(new PlayerShopResult { Success = true, PlayerShopID = 7 });

            Assert.Equal("ok", await RecordedOutcome(result));
        }

        [Fact]
        public async Task OutcomesTheFilterAlreadyRecognised_AreUnchanged()
        {
            Assert.Equal("ok", await RecordedOutcome(new ObjectResult(new SuccessAndErrorMessage { Success = true })));
            Assert.Equal("refused: Unknown role.",
                await RecordedOutcome(new BadRequestObjectResult(new SuccessAndErrorMessage { Success = false, ErrorMessage = "Unknown role." })));
            Assert.Equal("http 404", await RecordedOutcome(new NotFoundResult()));
            Assert.Equal("ok", await RecordedOutcome(new OkResult()));
        }

        // Runs the filter around an action that ends in the given result and returns the outcome it wrote.
        private static async Task<string> RecordedOutcome(IActionResult result)
        {
            var audit = new RecordingAuditRepository();
            using var container = new Container();
            container.RegisterInstance<IAuditRepository>(audit);
            container.RegisterInstance<IHeaderCustomerGUID>(new FixedCustomer());

            var httpContext = new DefaultHttpContext();
            httpContext.Request.Method = HttpMethods.Post;
            httpContext.Request.Path = "/api/test";
            var actionContext = new ActionContext(httpContext, new RouteData(), new ActionDescriptor());
            var filters = new List<IFilterMetadata>();
            var executing = new ActionExecutingContext(actionContext, filters, new Dictionary<string, object>(), controller: null);
            var executed = new ActionExecutedContext(actionContext, filters, controller: null) { Result = result };

            await new AdminAuditFilter(container).OnActionExecutionAsync(executing, () => Task.FromResult(executed));

            string detail = Assert.IsType<string>(Assert.Single(audit.Details));
            return (string)JsonNode.Parse(detail)["outcome"];
        }

        private sealed class FixedCustomer : IHeaderCustomerGUID
        {
            public Guid CustomerGUID { get; set; } = Guid.NewGuid();
        }

        private sealed class RecordingAuditRepository : IAuditRepository
        {
            public List<object> Details { get; } = new List<object>();

            public Task Add(Guid customerGUID, string source, string actor, string action, string target, object detail, string clientIP = null)
            {
                Details.Add(detail);
                return Task.CompletedTask;
            }

            public Task<IEnumerable<AuditEntry>> GetRecent(Guid customerGUID, int limit, string search) => throw new NotSupportedException();
        }
    }
}
