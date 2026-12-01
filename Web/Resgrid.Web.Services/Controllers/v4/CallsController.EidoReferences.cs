using System;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;
using Resgrid.Config;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Providers.Claims;
using Resgrid.Web.Services.Attributes;

namespace Resgrid.Web.Services.Controllers.v4
{
	public partial class CallsController
	{
		/// <summary>Advertises the supported Incident Data API version.</summary>
		[HttpGet("~/IncidentData/Versions")]
		[Authorize(Policy = ResgridResources.Call_View)]
		[DepartmentApiKeyScope(DepartmentApiKeyScopes.CallsRead)]
		public IActionResult IncidentDataVersions() =>
			CanUseEido() ? Ok(new[] { new { versions = new[] { new { major = 1, minor = 0 } } } }) : NotFound();

		/// <summary>Issues a stable, requester-specific reference for an authorized local incident.</summary>
		[HttpGet("~/IncidentData/v1/references/{incidentId}")]
		[Produces("text/plain")]
		[Authorize(Policy = ResgridResources.Call_View)]
		[DepartmentApiKeyScope(DepartmentApiKeyScopes.CallsRead)]
		public async Task<IActionResult> CreateEidoReference(string incidentId)
		{
			if (!CanUseEido())
				return NotFound();

			var callId = LocalCallId(incidentId, Ng911Config.ElementId);
			if (!callId.HasValue)
				return NotFound();

			if (!TryGetReferenceConfiguration(out var baseUrl, out var secret))
				return StatusCode(StatusCodes.Status503ServiceUnavailable);

			var allowed = await ReadEidoAsync(callId.Value, negotiate: false);
			if (allowed is not ContentResult)
				return allowed;

			var identity = ReferenceIdentity();
			if (identity == null)
				return StatusCode(StatusCodes.Status403Forbidden);

			var callNumber = callId.Value.ToString(CultureInfo.InvariantCulture);
			var signature = SignReference(secret, identity, callNumber);
			return Content($"{baseUrl}/IncidentData/v1/dereference/{callNumber}.{WebEncoders.Base64UrlEncode(signature)}", "text/plain");
		}

		/// <summary>Redeems a reference once for the same authenticated requester.</summary>
		[HttpGet("~/IncidentData/v1/dereference/{reference}")]
		[Produces(EidoMediaType)]
		[Authorize(Policy = ResgridResources.Call_View)]
		[DepartmentApiKeyScope(DepartmentApiKeyScopes.CallsRead)]
		public async Task<IActionResult> DereferenceEido(string reference)
		{
			if (!CanUseEido())
				return NotFound();

			if (!TryGetReferenceConfiguration(out _, out var secret))
				return StatusCode(StatusCodes.Status503ServiceUnavailable);

			var identity = ReferenceIdentity();
			var parts = reference?.Split('.', 2);
			if (identity == null || parts?.Length != 2 || parts[1].Length != 43 ||
				!int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var callId) ||
				callId <= 0 || parts[0] != callId.ToString(CultureInfo.InvariantCulture))
				return NotFound();

			try
			{
				var signature = WebEncoders.Base64UrlDecode(parts[1]);
				if (!CryptographicOperations.FixedTimeEquals(signature, SignReference(secret, identity, parts[0])))
					return NotFound();
			}
			catch (FormatException)
			{
				return NotFound();
			}

			if (!Request.Headers.ContainsKey(HeaderNames.Accept))
				return StatusCode(StatusCodes.Status406NotAcceptable);
			var result = await ReadEidoAsync(callId);
			if (result is not ContentResult)
				return result;

			var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{identity}\n{parts[0]}")));
			try
			{
				return await _inboundEmailReceiptsService.ConsumeEidoReferenceAsync(DepartmentId, key, HttpContext.RequestAborted)
					? result : NotFound();
			}
			catch (Exception error) when (error is not OperationCanceledException)
			{
				Logging.LogException(error, "The EIDO dereference receipt could not be recorded.");
				return StatusCode(StatusCodes.Status500InternalServerError);
			}
		}

		private string ReferenceIdentity()
		{
			var keyId = User.FindFirst(DepartmentApiKeyScopes.KeyIdClaimType)?.Value;
			if (IsDepartmentApiKeyRequest)
				return string.IsNullOrWhiteSpace(keyId) ? null : $"key:{keyId}";
			return string.IsNullOrWhiteSpace(UserId) ? null : $"user:{UserId}";
		}

		private byte[] SignReference(byte[] secret, string identity, string callId) =>
			HMACSHA256.HashData(secret, Encoding.UTF8.GetBytes(FormattableString.Invariant($"{DepartmentId}\n{identity}\n{callId}")));

		private static bool TryGetReferenceConfiguration(out string baseUrl, out byte[] secret)
		{
			baseUrl = null;
			secret = null;
			if (!Uri.TryCreate(EidoConveyanceConfig.PublicBaseUrl, UriKind.Absolute, out var url) ||
				url.Scheme != Uri.UriSchemeHttps || string.IsNullOrEmpty(url.Host) || !string.IsNullOrEmpty(url.Query) ||
				!string.IsNullOrEmpty(url.UserInfo) || !string.IsNullOrEmpty(url.Fragment))
				return false;

			try
			{
				secret = Convert.FromBase64String(EidoConveyanceConfig.ReferenceSigningKey ?? "");
			}
			catch (FormatException)
			{
				return false;
			}

			baseUrl = url.AbsoluteUri.TrimEnd('/');
			return secret.Length >= 32;
		}
	}
}
