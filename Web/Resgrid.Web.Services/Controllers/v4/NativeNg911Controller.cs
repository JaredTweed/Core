using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Resgrid.Config;
using Resgrid.Model.Services;
using Resgrid.Providers.Claims;
using Resgrid.Web.Services.ApplicationCore.Ng911;
using IAuthorizationService = Resgrid.Model.Services.IAuthorizationService;

namespace Resgrid.Web.Services.Controllers.v4
{
	/// <summary>Native NG9-1-1 services for authorized CAD operators.</summary>
	[Route("api/v{VersionId:apiVersion}/NativeNg911")]
	[ApiVersion("4.0")]
	[ApiExplorerSettings(GroupName = "v4")]
	public sealed class NativeNg911Controller : V4AuthenticatedApiControllerbase
	{
		private readonly LostLocationClient _locations;
		private readonly IAuthorizationService _authorization;
		private readonly IDepartmentDataProtectionService _dataProtection;

		public NativeNg911Controller(LostLocationClient locations, IAuthorizationService authorization,
			IDepartmentDataProtectionService dataProtection)
		{
			_locations = locations;
			_authorization = authorization;
			_dataProtection = dataProtection;
		}

		/// <summary>Validates a structured civic address against the department's configured LVF.</summary>
		[HttpPost("ValidateLocation")]
		[Authorize(Policy = ResgridResources.Call_Create)]
		[RequestSizeLimit(16384)]
		[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
		public async Task<ActionResult<LostLocationValidation>> ValidateLocation([FromBody] Dictionary<string, string> address)
		{
			if (NativeNg911Config.DepartmentId <= 0 || DepartmentId != NativeNg911Config.DepartmentId)
				return NotFound();

			if (!await _authorization.CanUserCreateCallAsync(UserId, DepartmentId) ||
				await _dataProtection.IsProtectionEnforcedAsync(DepartmentId))
				return StatusCode(StatusCodes.Status403Forbidden);

			if (!LostLocationClient.IsValidAddress(address))
				return BadRequest("Provide an uppercase ISO country code and at least one recognized civic address field.");

			if (!Uri.TryCreate(NativeNg911Config.LocationValidationUrl, UriKind.Absolute, out var endpoint) ||
				endpoint.Scheme != Uri.UriSchemeHttps || string.IsNullOrEmpty(endpoint.Host) ||
				!string.IsNullOrEmpty(endpoint.UserInfo) || !string.IsNullOrEmpty(endpoint.Fragment))
				return StatusCode(StatusCodes.Status503ServiceUnavailable);

			var cancellationToken = HttpContext.RequestAborted;
			try
			{
				return Ok(await _locations.ValidateAsync(endpoint, address, cancellationToken));
			}
			catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
			{
				return StatusCode(StatusCodes.Status504GatewayTimeout);
			}
			catch (Exception error) when (error is HttpRequestException or XmlException or FormatException)
			{
				return StatusCode(StatusCodes.Status502BadGateway);
			}
		}
	}
}
