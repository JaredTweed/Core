using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;
using Resgrid.Config;
using Resgrid.Model;
using Resgrid.Providers.Claims;
using Resgrid.Web.Services.ApplicationCore.Ng911;
using Resgrid.Web.Services.Attributes;
using Resgrid.Web.Services.Models.v4.Calls;

namespace Resgrid.Web.Services.Controllers.v4
{
	public partial class CallsController
	{
		private const string EidoMediaType = "application/emergency.eido+json";

		/// <summary>Creates a pending call for dispatcher review from an EIDO 1.0 document.</summary>
		[HttpPost("Eido")]
		[Consumes("application/json", EidoMediaType)]
		[RequestSizeLimit(1048576)]
		[Authorize(Policy = ResgridResources.Call_Create)]
		[DepartmentApiKeyScope(DepartmentApiKeyScopes.CallsCreate)]
		public async Task<ActionResult<SaveCallResult>> ImportEido(CancellationToken cancellationToken)
		{
			if (!CanUseEido())
				return NotFound();

			NewCallInput input;
			try
			{
				using var document = await JsonDocument.ParseAsync(Request.Body, new JsonDocumentOptions { MaxDepth = 48 },
					HttpContext.RequestAborted);
				if (!EidoDocument.TryRead(document.RootElement, out input, out var error))
					return BadRequest(error);
			}
			catch (JsonException)
			{
				return BadRequest("The request body is not valid EIDO JSON.");
			}

			var priorities = await _callsService.GetActiveCallPrioritiesForDepartmentAsync(DepartmentId);
			var priority = priorities?.OrderByDescending(item => item.IsDefault).ThenBy(item => item.Sort)
				.ThenBy(item => item.DepartmentCallPriorityId).FirstOrDefault();
			if (priority == null)
				return StatusCode(StatusCodes.Status503ServiceUnavailable);

			input.Priority = priority.DepartmentCallPriorityId;

			var lastSeparator = input.ExternalId.LastIndexOf(':');
			var prefix = "urn:emergency:uid:incidentid:";
			var trackingKey = prefix + input.ExternalId[prefix.Length..(lastSeparator + 1)] +
				input.ExternalId[(lastSeparator + 1)..].ToLowerInvariant();
			var receiptKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(trackingKey)));

			return await SaveNewCallAsync(input, cancellationToken, receiptKey);
		}

		/// <summary>Exports a locally originated Resgrid call as EIDO 1.0.</summary>
		[HttpGet("{callId:int}/Eido")]
		[Produces(EidoMediaType)]
		[Authorize(Policy = ResgridResources.Call_View)]
		[DepartmentApiKeyScope(DepartmentApiKeyScopes.CallsRead)]
		public Task<IActionResult> ExportEido(int callId) => ReadEidoAsync(callId);

		private async Task<IActionResult> ReadEidoAsync(int callId, bool negotiate = true, bool setResponseHeaders = true)
		{
			if (!CanUseEido())
				return NotFound();

			if (setResponseHeaders)
			{
				Response.Headers.CacheControl = "no-store";
				Response.Headers.Vary = HeaderNames.Accept;
			}
			if (negotiate && !AcceptsEido())
				return StatusCode(StatusCodes.Status406NotAcceptable);

			var call = await _callsService.GetCallByIdAsync(callId);
			if (call == null || call.DepartmentId != DepartmentId || call.IsDeleted || call.CallSource == (int)CallSources.Eido ||
				EidoDocument.IsTrackedIncident(call.ExternalIdentifier))
				return NotFound();

			if (!await CanViewOrEditCallAsync(callId, edit: false) ||
				await _dataProtectionService.IsProtectionEnforcedAsync(DepartmentId))
				return StatusCode(StatusCodes.Status403Forbidden);

			var elementId = Ng911Config.ElementId?.ToLowerInvariant();
			var agencyId = Ng911Config.AgencyId?.ToLowerInvariant();
			var agencyType = Ng911Config.AgencyType;
			if (Uri.CheckHostName(elementId) != UriHostNameType.Dns || Uri.CheckHostName(agencyId) != UriHostNameType.Dns ||
				string.IsNullOrWhiteSpace(agencyType))
				return StatusCode(StatusCodes.Status503ServiceUnavailable);

			Dictionary<string, string> typeMap;
			try
			{
				typeMap = JsonSerializer.Deserialize<Dictionary<string, string>>(Ng911Config.IncidentTypeMap ?? "{}");
			}
			catch (JsonException)
			{
				return StatusCode(StatusCodes.Status503ServiceUnavailable);
			}

			var commonType = "TROUBLE";
			if (call.Type != null && typeMap != null && typeMap.TryGetValue(call.Type, out var mappedType) &&
				!string.IsNullOrWhiteSpace(mappedType))
				commonType = mappedType;

			var eido = EidoDocument.Write(call, agencyId, elementId, agencyType, commonType, DateTimeOffset.UtcNow);
			return Content(JsonSerializer.Serialize(eido), EidoMediaType, Encoding.UTF8);
		}

		private bool CanUseEido()
			=> Ng911Config.DepartmentId > 0 && !IsSystemApiKeyRequest && !IsBigBoardSession && DepartmentId == Ng911Config.DepartmentId;

		private bool AcceptsEido()
		{
			return !Request.Headers.TryGetValue(HeaderNames.Accept, out var header) || AcceptsEido(header.ToArray());
		}

		private static bool AcceptsEido(IList<string> header)
		{
			if (!MediaTypeHeaderValue.TryParseStrictList(header, out var offers))
				return false;

			return offers.Any(offer =>
				(offer.Quality ?? 1) > 0 &&
				string.Equals(offer.MediaType.Value, EidoMediaType, StringComparison.OrdinalIgnoreCase) &&
				offer.Parameters.Any(parameter => string.Equals(parameter.Name.Value, "version", StringComparison.OrdinalIgnoreCase) &&
					parameter.Value.Value?.Trim('"').Split(',').Any(version =>
						int.TryParse(version.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var major) && major == 1) == true));
		}
	}
}
