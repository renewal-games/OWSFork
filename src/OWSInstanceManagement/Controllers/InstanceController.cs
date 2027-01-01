using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Options;
using SimpleInjector;
using OWSData.Models.StoredProcs;
using OWSShared.Interfaces;
using OWSInstanceManagement.Requests.Instance;
using OWSData.Models.Composites;
using OWSData.Repositories.Interfaces;
using OWSShared.Options;
using System.Net.Http;
using Serilog;
using OWSInstanceManagement.Filters;

namespace OWSInstanceManagement.Controllers
{
    // Launcher, PublicAPI and Management calls carry [RequireSamsaraServiceKey]. The UE zone server's calls
    // (GetZoneInstance, GetZoneInstancesForZone, UpdateNumberOfPlayers, GetCurrentWorldTime) send only
    // X-CustomerGUID today, so they stay ungated until the plugin sends the key on InstanceManagementAPI requests.
    [Route("api/[controller]")]
    [ApiController]
    public class InstanceController : Controller
    {
        private readonly Container _container;
        private readonly IInstanceManagementRepository _instanceManagementRepository;
        private readonly ICharactersRepository _charactersRepository;
        private readonly IOptions<RabbitMQOptions> _rabbitMQOptions;
        private readonly IHeaderCustomerGUID _customerGuid;

        public InstanceController(Container container,
            IInstanceManagementRepository instanceManagementRepository,
            ICharactersRepository charactersRepository,
            IOptions<RabbitMQOptions> rabbitMQOptions,
            IHeaderCustomerGUID customerGuid)
        {
            _container = container;
            _instanceManagementRepository = instanceManagementRepository;
            _charactersRepository = charactersRepository;
            _rabbitMQOptions = rabbitMQOptions;
            _customerGuid = customerGuid;
        }

        public override void OnActionExecuting(ActionExecutingContext context)
        {
            IHeaderCustomerGUID customerGuid = _container.GetInstance<IHeaderCustomerGUID>();

            if (customerGuid.CustomerGUID == Guid.Empty)
            {
                context.Result = new UnauthorizedResult();
            }
        }

        [HttpPost]
        [Route("SetZoneInstanceStatus")]
        [RequireSamsaraServiceKey]
        [Produces(typeof(SuccessAndErrorMessage))]
        /*[SwaggerOperation("ByName")]
        [SwaggerResponse(200)]
        [SwaggerResponse(404)]*/
        public async Task<IActionResult> SetZoneInstanceStatusRequest([FromBody] SetZoneInstanceStatusRequest request)
        {
            request.SetData(_instanceManagementRepository, _customerGuid);

            return await request.Handle();
        }

        [HttpPost]
        [Route("ShutDownServerInstance")]
        [RequireSamsaraServiceKey]
        [Produces(typeof(SuccessAndErrorMessage))]
        /*[SwaggerOperation("ByName")]
        [SwaggerResponse(200)]
        [SwaggerResponse(404)]*/
        public async Task<IActionResult> ShutDownServerInstance([FromBody] ShutDownServerInstanceRequest request)
        {
            request.SetData(_rabbitMQOptions, _instanceManagementRepository, _customerGuid);

            return await request.Handle();
        }

        [HttpPost]
        [Route("CompleteZoneInstanceShutdown")]
        [RequireSamsaraServiceKey]
        [Produces(typeof(SuccessAndErrorMessage))]
        public async Task<IActionResult> CompleteZoneInstanceShutdown([FromBody] CompleteZoneInstanceShutdownRequest request)
        {
            request.SetData(_instanceManagementRepository, _customerGuid);

            return await request.Handle();
        }

        [HttpPost]
        [Route("CleanUpInstances")]
        [RequireSamsaraServiceKey]
        [Produces(typeof(SuccessAndErrorMessage))]
        //Deterministic sweep of stale CharOnMapInstance rows and dead MapInstances. Called on a
        //timer by the Instance Launcher health monitor; previously this cleanup only ran
        //piggybacked on player joins, so with no joins nothing was ever reconciled.
        public async Task<IActionResult> CleanUpInstances([FromBody] CleanUpInstancesRequest request)
        {
            request.SetData(_charactersRepository, _customerGuid);

            return await request.Handle();
        }

        [HttpPost]
        [Route("RegisterLauncher")]
        [RequireSamsaraServiceKey]
        [Produces(typeof(SuccessAndErrorMessage))]
        /*[SwaggerOperation("ByName")]
        [SwaggerResponse(200)]
        [SwaggerResponse(404)]*/
        public async Task<SuccessAndErrorMessage> RegisterLauncher([FromBody] RegisterInstanceLauncherRequest request)
        {
            request.SetData(_instanceManagementRepository, _customerGuid);

            return await request.Handle();
        }

        [HttpPost]
        [Route("SpinUpServerInstance")]
        [RequireSamsaraServiceKey]
        [Produces(typeof(SuccessAndErrorMessage))]
        /*[SwaggerOperation("ByName")]
        [SwaggerResponse(200)]
        [SwaggerResponse(404)]*/
        public async Task<IActionResult> SpinUpServerInstance([FromBody] SpinUpServerInstanceRequest request)
        {
            request.SetData(_rabbitMQOptions, _instanceManagementRepository, _customerGuid);

            return await request.Handle();
        }

        [HttpGet]
        [Route("StartInstanceLauncher")]
        [RequireSamsaraServiceKey]
        [Produces(typeof(int))]
        /*[SwaggerOperation("ByName")]
        [SwaggerResponse(200)]
        [SwaggerResponse(404)]*/
        public async Task<IActionResult> StartInstanceLauncher()
        {
            StartInstanceLauncherRequest request = new StartInstanceLauncherRequest();

            if (!Guid.TryParse(Request.Headers["X-LauncherGUID"].FirstOrDefault(), out var launcherGuid)
                || launcherGuid == Guid.Empty)
            {
                return BadRequest("A valid X-LauncherGUID header is required.");
            }

            request.SetData(_instanceManagementRepository, launcherGuid.ToString(), _customerGuid);

            return await request.Handle();
        }

        [HttpPost]
        [Route("ShutDownInstanceLauncher")]
        [RequireSamsaraServiceKey]
        [Produces(typeof(SuccessAndErrorMessage))]
        /*[SwaggerOperation("ByName")]
        [SwaggerResponse(200)]
        [SwaggerResponse(404)]*/
        public async Task<IActionResult> ShutDownInstanceLauncher([FromBody] ShutDownInstanceLauncherRequest request)
        {
            if (!Guid.TryParse(Request.Headers["X-LauncherGUID"].FirstOrDefault(), out var launcherGuid)
                || launcherGuid == Guid.Empty)
            {
                return BadRequest("A valid X-LauncherGUID header is required.");
            }

            request.SetData(_instanceManagementRepository, _customerGuid, launcherGuid);

            return await request.Handle();
        }

        [HttpPost]
        [Route("GetServerToConnectTo")]
        [RequireSamsaraServiceKey]
        [Produces(typeof(JoinMapByCharName))]
        /*[SwaggerOperation("ByName")]
        [SwaggerResponse(200)]
        [SwaggerResponse(404)]*/
        public async Task<IActionResult> GetServerToConnectToRequest([FromBody] GetServerToConnectToRequest request)
        {
            request.SetData(_rabbitMQOptions, _charactersRepository, _customerGuid);

            return await request.Handle();
        }

        /// <summary>
        /// GetZoneInstance
        /// </summary>
        /// <remarks>
        /// Get information on the server instance that matches the ZoneInstanceId in the POST data
        /// </remarks>
        [HttpPost]
        [Route("GetZoneInstance")]
        [Produces(typeof(GetServerInstanceFromPort))]
        public async Task<GetServerInstanceFromPort> GetZoneInstance([FromBody] int ZoneInstanceId)
        {
            GetZoneInstanceRequest request = new GetZoneInstanceRequest(ZoneInstanceId, _instanceManagementRepository, _customerGuid);
            return await request.Handle();
        }

        //For the launcher: the values a spin-up command must match. Separate from GetZoneInstance because zone servers read
        //that one and react to what it returns. An unknown instance comes back as an empty row.
        [HttpPost]
        [Route("GetZoneInstanceForSpinUp")]
        [RequireSamsaraServiceKey]
        [Produces(typeof(GetServerInstanceFromPort))]
        public async Task<GetServerInstanceFromPort> GetZoneInstanceForSpinUp([FromBody] int ZoneInstanceId)
        {
            return await _instanceManagementRepository.GetZoneInstanceForSpinUp(_customerGuid.CustomerGUID, ZoneInstanceId) ?? new GetServerInstanceFromPort();
        }

        //For the launcher, just before it starts a zone instance's server: renews the row so cleanup doesn't delete it while the
        //server boots. Success is false when the row is gone, stale or no longer waiting for a server, and nothing may be started.
        [HttpPost]
        [Route("ClaimZoneInstanceForSpinUp")]
        [RequireSamsaraServiceKey]
        [Produces(typeof(SuccessAndErrorMessage))]
        public async Task<SuccessAndErrorMessage> ClaimZoneInstanceForSpinUp([FromBody] int ZoneInstanceId)
        {
            bool claimed = await _instanceManagementRepository.ClaimZoneInstanceForSpinUp(_customerGuid.CustomerGUID, ZoneInstanceId);

            return new SuccessAndErrorMessage
            {
                Success = claimed,
                ErrorMessage = claimed ? "" : $"Zone Instance {ZoneInstanceId} is gone, stale or no longer waiting for a server."
            };
        }

        [HttpPost]
        [Route("GetServerInstanceFromPort")]
        [Produces(typeof(GetServerInstanceFromPort))]
        /*[SwaggerOperation("ByName")]
        [SwaggerResponse(200)]
        [SwaggerResponse(404)]*/
        public async Task<GetServerInstanceFromPort> GetServerInstanceFromPort([FromBody] GetServerInstanceFromPortRequest request)
        {
            request.SetData(_instanceManagementRepository, _customerGuid, Request.HttpContext.Connection.RemoteIpAddress.ToString());

            return await request.Handle();
        }

        [HttpPost]
        [Route("GetZoneInstancesForWorldServer")]
        [RequireSamsaraServiceKey]
        [Produces(typeof(IEnumerable<GetZoneInstancesForWorldServer>))]
        /*[SwaggerOperation("ByName")]
        [SwaggerResponse(200)]
        [SwaggerResponse(404)]*/
        public async Task<IActionResult> GetZoneInstancesForWorldServer([FromBody] GetZoneInstancesForWorldServerRequest request)
        {
            request.SetData(_instanceManagementRepository, _customerGuid);

            return await request.Handle();
        }

        [HttpPost]
        [Route("UpdateNumberOfPlayers")]
        [Produces(typeof(SuccessAndErrorMessage))]
        /*[SwaggerOperation("ByName")]
        [SwaggerResponse(200)]
        [SwaggerResponse(404)]*/
        public async Task<IActionResult> UpdateNumberOfPlayers([FromBody] UpdateNumberOfPlayersRequest request)
        {
            request.SetData(_instanceManagementRepository, _customerGuid);

            return await request.Handle();
        }

        [HttpPost]
        [Route("ZoneProcessExited")]
        [RequireSamsaraServiceKey]
        [Produces(typeof(SuccessAndErrorMessage))]
        public async Task<IActionResult> ZoneProcessExited([FromBody] ZoneProcessExitedRequest request)
        {
            request.SetData(_instanceManagementRepository, _customerGuid, _container.GetInstance<IAuditRepository>());

            return await request.Handle();
        }

        [HttpPost]
        [Route("GetZoneInstancesForZone")]
        [Produces(typeof(IEnumerable<GetZoneInstancesForZone>))]
        public async Task<IActionResult> GetZoneInstancesForZone([FromBody] GetZoneInstancesForZoneRequest request)
        {
            request.SetData(_instanceManagementRepository, _customerGuid);

            return await request.Handle();
        }

        [HttpPost]
        [Route("GetCurrentWorldTime")]
        [Produces(typeof(GetCurrentWorldTime))]
        public async Task<IActionResult> GetCurrentWorldTime([FromBody] GetCurrentWorldTimeRequest request)
        {
            request.SetData(_instanceManagementRepository, _customerGuid);

            return await request.Handle();
        }
    }
}
