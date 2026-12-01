using System;
using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using NUnit.Framework;
using Resgrid.Config;
using Resgrid.Model;
using Resgrid.Web.Services.ApplicationCore.Ng911;

namespace Resgrid.Tests.Web.Services
{
	public partial class CallsControllerSaveCallIdempotencyTests
	{
		[Test]
		public async Task Eido_reference_is_stable_and_can_be_redeemed_only_once_by_the_original_requester()
		{
			var originalDepartment = Ng911Config.DepartmentId;
			var originalElement = Ng911Config.ElementId;
			var originalAgency = Ng911Config.AgencyId;
			var originalAgencyType = Ng911Config.AgencyType;
			var originalBaseUrl = EidoConveyanceConfig.PublicBaseUrl;
			var originalKey = EidoConveyanceConfig.ReferenceSigningKey;
			try
			{
				Ng911Config.DepartmentId = DepartmentId;
				Ng911Config.ElementId = "cad.example.org";
				Ng911Config.AgencyId = "dispatch.example.org";
				Ng911Config.AgencyType = "fire";
				EidoConveyanceConfig.PublicBaseUrl = "https://cad.example.org/interop";
				EidoConveyanceConfig.ReferenceSigningKey = Convert.ToBase64String(new byte[32]);
				_saved.Add(new Call { CallId = 700, DepartmentId = DepartmentId, Name = "Structure fire" });
				var controller = Controller(null);
				var id = EidoDocument.IncidentId(700, Ng911Config.ElementId);

				var versions = controller.IncidentDataVersions().Should().BeOfType<OkObjectResult>().Subject;
				using var versionDocument = JsonDocument.Parse(JsonSerializer.Serialize(versions.Value));
				versionDocument.RootElement[0].GetProperty("versions")[0].GetProperty("major").GetInt32().Should().Be(1);

				var link = (await controller.CreateEidoReference(id)).Should().BeOfType<ContentResult>().Subject.Content;
				link.Should().StartWith("https://cad.example.org/interop/IncidentData/v1/dereference/");
				(await controller.CreateEidoReference(id)).Should().BeOfType<ContentResult>().Which.Content.Should().Be(link);
				var token = new Uri(link).Segments.Last();

				(await controller.DereferenceEido(token)).Should().BeOfType<StatusCodeResult>().Which.StatusCode.Should().Be(406);
				controller.Request.Headers.Accept = "application/emergency.eido+json; version=1";

				var originalUser = controller.HttpContext.User;
				controller.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity(new[]
				{
					new Claim(ClaimTypes.PrimarySid, "another-user"),
					new Claim(ClaimTypes.PrimaryGroupSid, DepartmentId.ToString())
				}, "test"));
				(await controller.DereferenceEido(token)).Should().BeOfType<NotFoundResult>();
				controller.HttpContext.User = originalUser;

				(await controller.DereferenceEido(token)).Should().BeOfType<ContentResult>();
				await _receipts.PurgeReceivedBeforeAsync(DateTime.UtcNow.AddDays(8));
				(await controller.DereferenceEido(token)).Should().BeOfType<NotFoundResult>();
			}
			finally
			{
				Ng911Config.DepartmentId = originalDepartment;
				Ng911Config.ElementId = originalElement;
				Ng911Config.AgencyId = originalAgency;
				Ng911Config.AgencyType = originalAgencyType;
				EidoConveyanceConfig.PublicBaseUrl = originalBaseUrl;
				EidoConveyanceConfig.ReferenceSigningKey = originalKey;
			}
		}

		[Test]
		public async Task Eido_retrieval_negotiates_the_major_version_and_checks_department_ownership()
		{
			var originalDepartment = Ng911Config.DepartmentId;
			var originalElement = Ng911Config.ElementId;
			var originalAgency = Ng911Config.AgencyId;
			var originalAgencyType = Ng911Config.AgencyType;
			try
			{
				Ng911Config.DepartmentId = DepartmentId;
				Ng911Config.ElementId = "cad.example.org";
				Ng911Config.AgencyId = "dispatch.example.org";
				Ng911Config.AgencyType = "fire";
				_saved.Add(new Call { CallId = 700, DepartmentId = DepartmentId, Name = "Structure fire" });
				var controller = Controller(null);
				var id = EidoDocument.IncidentId(700, Ng911Config.ElementId);

				foreach (var invalidId in new[]
				{
					EidoDocument.IncidentId(700, "another.example.org"),
					id.Replace("0000000700", "000000000700"),
					EidoDocument.IncidentId(0, Ng911Config.ElementId)
				})
				{
					var missing = await controller.RetrieveEido(invalidId);
					missing.Should().BeOfType<NotFoundResult>();
				}

				controller.Request.Headers.Accept = "application/emergency.eido+json; version=2";
				var incompatible = await controller.RetrieveEido(id);
				incompatible.Should().BeOfType<StatusCodeResult>().Which.StatusCode.Should().Be(406);

				controller.Request.Headers.Accept = "application/emergency.eido+json; version=\"1,2\"";
				var found = await controller.RetrieveEido(id);
				var content = found.Should().BeOfType<ContentResult>().Subject;
				content.ContentType.Should().StartWith("application/emergency.eido+json");
				using var document = JsonDocument.Parse(content.Content);
				document.RootElement.GetProperty("$id").GetString().Should().Be(id);

				_saved[0].DepartmentId++;
				var outsideDepartment = await controller.RetrieveEido(id);
				outsideDepartment.Should().BeOfType<NotFoundResult>();
			}
			finally
			{
				Ng911Config.DepartmentId = originalDepartment;
				Ng911Config.ElementId = originalElement;
				Ng911Config.AgencyId = originalAgency;
				Ng911Config.AgencyType = originalAgencyType;
			}
		}
	}
}
