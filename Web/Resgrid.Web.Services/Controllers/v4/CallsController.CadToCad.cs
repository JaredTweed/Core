using System;
using System.Globalization;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Resgrid.Config;
using Resgrid.Model;
using Resgrid.Providers.Claims;
using Resgrid.Web.Services.ApplicationCore.Ng911;
using Resgrid.Web.Services.Attributes;

namespace Resgrid.Web.Services.Controllers.v4
{
	public partial class CallsController
	{
		/// <summary>Retrieves the current EIDO for a locally originated incident tracking identifier.</summary>
		[HttpGet("~/IncidentData/v1/incidents/{incidentId}")]
		[Produces(EidoMediaType)]
		[Authorize(Policy = ResgridResources.Call_View)]
		[DepartmentApiKeyScope(DepartmentApiKeyScopes.CallsRead)]
		public async Task<IActionResult> RetrieveEido(string incidentId)
		{
			var callId = LocalCallId(incidentId, Ng911Config.ElementId);
			return callId.HasValue ? await ReadEidoAsync(callId.Value) : NotFound();
		}

		private static int? LocalCallId(string incidentId, string elementId)
		{
			if (!EidoDocument.IsTrackedIncident(incidentId))
				return null;

			var parts = incidentId.Split(':');
			if (!int.TryParse(parts[4], NumberStyles.None, CultureInfo.InvariantCulture, out var callId) || callId <= 0)
				return null;

			return string.Equals(incidentId, EidoDocument.IncidentId(callId, elementId), StringComparison.OrdinalIgnoreCase) ? callId : null;
		}
	}
}
