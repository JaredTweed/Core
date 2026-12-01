using System;
using System.Text.Json;
using System.Text.Json.Nodes;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Web.Services.ApplicationCore.Ng911;

namespace Resgrid.Tests.Ng911
{
	[TestFixture]
	public class EidoDocumentTests
	{
		private const string Element = "cad.example.org";
		private const string Agency = "dispatch.example.org";
		private static readonly DateTimeOffset SnapshotTime = DateTimeOffset.Parse("2026-01-01T12:00:00Z");

		private static JsonObject Snapshot()
		{
			var call = new Call
			{
				CallId = 700,
				Name = "Structure fire",
				NatureOfCall = "Smoke showing",
				Notes = "<b>Use the north entrance</b>",
				IncidentNumber = "2026-0001",
				Type = "Fire",
				GeoLocationData = "49.8951,-97.1384",
				Address = "123 Main Street",
				State = (int)CallStates.Active
			};

			return JsonSerializer.SerializeToNode(EidoDocument.Write(call, Agency, Element, "fire", "FSTRU", SnapshotTime)).AsObject();
		}

		[Test]
		public void Exported_snapshot_projects_to_a_pending_call_with_location_and_notes()
		{
			var snapshot = Snapshot();
			using var json = JsonDocument.Parse(snapshot.ToJsonString());
			var success = EidoDocument.TryRead(json.RootElement, out var input, out var error);
			Assert.That(success, Is.True, error);
			Assert.Multiple(() =>
			{
				Assert.That(input.IsPending, Is.True);
				Assert.That(input.ExternalId, Is.EqualTo("urn:emergency:uid:incidentid:0000000700:cad.example.org"));
				Assert.That(input.Name, Is.EqualTo("Structure fire"));
				Assert.That(input.IncidentId, Is.EqualTo("2026-0001"));
				Assert.That(input.Address, Is.EqualTo("123 Main Street"));
				Assert.That(input.Geolocation, Is.EqualTo("49.8951,-97.1384"));
				Assert.That(input.Note, Does.Contain("Smoke showing").And.Contain("Use the north entrance"));
			});
		}

		[Test]
		public void Call_transfer_without_incident_component_can_supply_a_callback()
		{
			var snapshot = Snapshot();
			snapshot.Remove("incidentComponent");
			snapshot["callComponent"] = JsonNode.Parse("""
				[{
					"$id": "urn:emergency:uid:callid:1234567890:cad.example.org",
					"lastUpdateTimeStamp": "2026-01-01T12:00:00Z",
					"updatedByAgencyReference": { "$ref": "dispatch.example.org" },
					"callStartTimestamp": "2026-01-01T12:00:00Z",
					"standardPrimaryCallType": "emergency",
					"callStateRegistryText": "callAnswered",
					"direction": "incoming",
					"callBackReference": { "$ref": "callback" }
				}]
				""");
			snapshot["callbackComponent"] = JsonNode.Parse("""
				[{
					"$id": "callback",
					"lastUpdateTimeStamp": "2026-01-01T12:00:00Z",
					"updatedByAgencyReference": { "$ref": "dispatch.example.org" },
					"callBackInformationUri": ["sip:caller@example.org", "tel:+12045550123"]
				}]
				""");

			using var document = JsonDocument.Parse(snapshot.ToJsonString());
			Assert.That(EidoDocument.TryRead(document.RootElement, out var input, out var error), Is.True, error);
			Assert.That(input.ContactInfo, Is.EqualTo("+12045550123"));
			Assert.That(input.IsPending, Is.True);
		}

		[TestCase("2.0")]
		[TestCase("1")]
		public void Unsupported_eido_versions_are_rejected(string version)
		{
			var snapshot = Snapshot();
			snapshot["eidoVersion"] = version;
			AssertRejected(snapshot.ToJsonString());
		}

		[Test]
		public void Duplicate_property_names_are_rejected()
			=> AssertRejected(Snapshot().ToJsonString().Insert(1, "\"eidoVersion\":\"1.0\","));

		[Test]
		public void Unresolved_location_references_are_rejected()
		{
			var snapshot = Snapshot();
			snapshot["incidentComponent"]["locationReference"][0]["$ref"] = "missing";
			AssertRejected(snapshot.ToJsonString());
		}

		[Test]
		public void Locations_by_reference_are_left_for_the_sender_to_resolve()
		{
			var snapshot = Snapshot();
			snapshot["locationComponent"][0].AsObject().Remove("locationByValue");
			snapshot["locationComponent"][0]["locationByReferenceUrl"] = "https://location.example.org/incident";
			AssertRejected(snapshot.ToJsonString());
		}

		[Test]
		public void Pidf_with_a_DTD_is_rejected()
		{
			var snapshot = Snapshot();
			snapshot["locationComponent"][0]["locationByValue"] =
				"<!DOCTYPE presence [<!ENTITY nested 'test'>]>" + snapshot["locationComponent"][0]["locationByValue"].GetValue<string>();
			AssertRejected(snapshot.ToJsonString());
		}

		private static void AssertRejected(string value)
		{
			using var document = JsonDocument.Parse(value);
			Assert.That(EidoDocument.TryRead(document.RootElement, out _, out var error), Is.False);
			Assert.That(error, Is.Not.Empty);
		}
	}
}
