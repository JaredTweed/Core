using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Web.Services.Models.v4.Calls;

namespace Resgrid.Web.Services.ApplicationCore.Ng911
{
	public static class EidoDocument
	{
		private const string IncidentPrefix = "urn:emergency:uid:incidentid:";
		private const string ComponentPrefix = "urn:emergency:uid:eidodatacomponent:";
		private static readonly Regex TrackingIdentifier = new(
			@"\Aurn:emergency:uid:incidentid:[a-z0-9]{10,32}:[a-z0-9.-]{1,253}\z",
			RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
		private static readonly XNamespace Pidf = "urn:ietf:params:xml:ns:pidf";
		private static readonly XNamespace Geopriv = "urn:ietf:params:xml:ns:pidf:geopriv10";
		private static readonly XNamespace Civic = "urn:ietf:params:xml:ns:pidf:geopriv10:civicAddr";
		private static readonly XNamespace Gml = "http://www.opengis.net/gml";

		public static bool TryRead(JsonElement root, out NewCallInput input, out string error)
		{
			input = null;
			error = "Expected an EIDO JSON object with unique property names.";
			if (root.ValueKind != JsonValueKind.Object || HasDuplicateProperties(root))
				return false;

			error = "Import requires EIDO 1.0 with a tracked incident and valid agency references.";
			var id = Text(root, "$id");
			var incident = Member(root, "incidentComponent");
			var incidentType = Text(incident, "incidentTypeCommonRegistryText");
			var calls = Components(root, "callComponent").ToArray();
			var agencies = Components(root, "agencyComponent").ToArray();

			if (Text(root, "eidoVersion") != "1.0" || string.IsNullOrWhiteSpace(Text(root, "issuingElementIdentification")) ||
				!IsTrackedIncident(id) ||
				agencies.Length == 0 || agencies.Any(agency => !HasPrologue(agency) ||
					!HasStringArray(agency, "agencyRoleDescriptionRegistryText") || !HasStringArray(agency, "agencyType")))
				return false;

			var agencyIds = agencies.Select(agency => Text(agency, "$id")).ToHashSet(StringComparer.Ordinal);
			if (agencyIds.Count != agencies.Length || !HasPrologue(root, agencyIds) ||
				agencies.Any(agency => !HasPrologue(agency, agencyIds)))
				return false;

			if (incident.ValueKind == JsonValueKind.Undefined ? calls.Length == 0 :
				!HasPrologue(incident, agencyIds) || string.IsNullOrWhiteSpace(incidentType))
				return false;

			error = "A call component is missing required call information.";
			if (calls.Any(call => !HasPrologue(call, agencyIds) || !HasTimestamp(call, "callStartTimestamp") ||
				string.IsNullOrWhiteSpace(Text(call, "standardPrimaryCallType")) ||
				string.IsNullOrWhiteSpace(Text(call, "callStateRegistryText")) ||
				Text(call, "direction") is not ("incoming" or "outgoing" or "internal")))
				return false;

			error = "An incident location or note reference is invalid or unresolved.";
			if (!TryResolve(root, incident, "locationReference", "locationComponent", agencyIds, out var locations) ||
				!TryResolve(root, incident, "notesReference", "notesComponent", agencyIds, out var notes) ||
				locations.Any(location => string.IsNullOrWhiteSpace(Text(location, "locationTypeDescriptionRegistryText"))) ||
				notes.Any(note => string.IsNullOrWhiteSpace(Text(note, "notesActionComments"))))
				return false;

			var transferCall = calls.FirstOrDefault(call => Text(call, "direction") == "incoming");
			if (transferCall.ValueKind == JsonValueKind.Undefined)
				transferCall = calls.FirstOrDefault();

			if (!TryResolve(root, transferCall, "locationReference", "locationComponent", agencyIds, out var callLocations) ||
				!TryResolve(root, transferCall, "notesReference", "notesComponent", agencyIds, out var callNotes))
				return false;

			var primaryLocation = locations.FirstOrDefault(location => Text(location, "locationTypeDescriptionRegistryText") == "CurrentIncident");
			if (primaryLocation.ValueKind == JsonValueKind.Undefined)
				primaryLocation = locations.FirstOrDefault(location => Text(location, "locationTypeDescriptionRegistryText") == "InitialIncident");

			string address = null;
			string point = null;
			var locationValue = Text(primaryLocation, "locationByValue");
			if (primaryLocation.ValueKind != JsonValueKind.Undefined &&
				(locationValue == null || !TryReadLocation(locationValue, out address, out point)))
			{
				error = "A referenced current or initial incident location requires a supported PIDF-LO civic address or WGS84 point by value.";
				return false;
			}

			var callbackId = Text(Member(transferCall, "callBackReference"), "$ref");
			var callback = Components(root, "callbackComponent").FirstOrDefault(component =>
				callbackId != null && Text(component, "$id") == callbackId && HasPrologue(component, agencyIds));
			var telephone = Components(callback, "callBackInformationUri")
				.Where(value => value.ValueKind == JsonValueKind.String)
				.Select(value => value.GetString())
				.FirstOrDefault(value => value.StartsWith("tel:", StringComparison.OrdinalIgnoreCase) &&
					value.Length is > 4 and <= 68 && value[4..].All(character => char.IsAsciiDigit(character) || "+-.()".Contains(character)));

			var noteLines = notes.Concat(callNotes).DistinctBy(item => Text(item, "$id"))
				.Select(item => Text(item, "notesActionComments")).Where(text => !string.IsNullOrWhiteSpace(text)).ToList();
			foreach (var callLocation in callLocations)
			{
				var type = Text(callLocation, "locationTypeDescriptionRegistryText");
				var value = Text(callLocation, "locationByValue");
				if (type is not ("Caller" or "RoutingLocation"))
					continue;

				if (value != null && TryReadLocation(value, out var callAddress, out var callPoint))
					noteLines.Add($"{type}: {System.Net.WebUtility.HtmlEncode(FirstText(callAddress, callPoint))}");
				else if (Text(callLocation, "locationByReferenceUrl") != null)
					noteLines.Add($"{type} was provided by reference and needs dispatcher verification.");
			}

			var title = FirstText(Text(incident, "incidentTypeInternalText"), incidentType) ??
				FirstText(Text(transferCall, "localCallType"), "NG911 call transfer");
			var name = StringHelpers.SanitizeHtmlForStorage(title);
			var note = StringHelpers.SanitizeHtmlForStorage(string.Join("\n", noteLines));
			if (string.IsNullOrWhiteSpace(name) || name.Length > 100 || incidentType?.Length > 100 ||
				address?.Length > 500 || Text(incident, "internalIncidentId")?.Length > 250)
			{
				error = "The EIDO contains a call name, type, incident number, or address outside Resgrid's supported field limits.";
				return false;
			}

			input = new NewCallInput
			{
				Name = name,
				Nature = name,
				Type = FirstText(Text(incident, "incidentTypeInternalCode"), incidentType),
				Note = note,
				Address = StringHelpers.SanitizeHtmlForStorage(address),
				Geolocation = point,
				ContactInfo = telephone?[4..],
				ExternalId = id,
				IncidentId = StringHelpers.SanitizeHtmlForStorage(Text(incident, "internalIncidentId")),
				IsPending = true
			};
			error = null;
			return true;
		}

		public static bool IsTrackedIncident(string identifier)
			=> !string.IsNullOrEmpty(identifier) && TrackingIdentifier.IsMatch(identifier) &&
				Uri.CheckHostName(identifier[(identifier.LastIndexOf(':') + 1)..]) == UriHostNameType.Dns;

		public static string IncidentId(int callId, string elementId)
			=> FormattableString.Invariant($"{IncidentPrefix}{callId:D10}:{elementId}");

		public static Dictionary<string, object> Write(Call call, string agencyId, string elementId, string agencyType,
			string commonIncidentType, DateTimeOffset snapshotTime)
		{
			var id = IncidentId(call.CallId, elementId);
			var timestamp = snapshotTime.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
			var agency = Prologue(agencyId, agencyId, timestamp);
			agency["agencyRoleDescriptionRegistryText"] = new[] { "Dispatching" };
			agency["agencyType"] = new[] { agencyType };
			agency["incidentOwningAgencyIndicator"] = true;

			var incident = Prologue(ComponentId(call.CallId, "incident", agencyId), agencyId, timestamp);
			incident["incidentTypeCommonRegistryText"] = commonIncidentType;
			AddText(incident, "incidentTypeInternalCode", call.Type);
			AddText(incident, "incidentTypeInternalText", PlainText(call.Name));
			AddText(incident, "internalIncidentId", FirstText(call.IncidentNumber, call.Number));
			incident["incidentPriorityInternalText"] = call.Priority.ToString(CultureInfo.InvariantCulture);
			incident["incidentStatusInternalText"] = new[] { ((CallStates)call.State).ToString() };
			var commonStatus = (CallStates)call.State switch
			{
				CallStates.Active => "Active",
				CallStates.Cancelled => "Cancelled",
				CallStates.Pending => null,
				_ => call.ClosedOn.HasValue ? "Closed" : null
			};
			if (commonStatus != null)
				incident["incidentStatusCommonRegistryText"] = new[] { commonStatus };

			var result = Prologue(id, agencyId, timestamp);
			result["eidoVersion"] = "1.0";
			result["issuingElementIdentification"] = elementId;
			result["agencyComponent"] = new[] { agency };
			result["incidentComponent"] = incident;

			var notes = new List<Dictionary<string, object>>();
			AddNote(notes, ComponentId(call.CallId, "nature", agencyId), agencyId, timestamp, call.NatureOfCall);
			AddNote(notes, ComponentId(call.CallId, "note", agencyId), agencyId, timestamp, call.Notes);

			if (notes.Count > 0)
			{
				result["notesComponent"] = notes;
				incident["notesReference"] = notes.Select(note => Reference((string)note["$id"])).ToArray();
			}

			var address = PlainText(call.Address);
			var location = WriteLocation(id, address, call.GeoLocationData);
			if (location != null)
			{
				var locationId = ComponentId(call.CallId, "location", agencyId);
				var component = Prologue(locationId, agencyId, timestamp);
				component["locationTypeDescriptionRegistryText"] = "CurrentIncident";
				component["locationByValue"] = location;
				AddText(component, "locationDescriptionText", address);
				result["locationComponent"] = new[] { component };
				incident["locationReference"] = new[] { Reference(locationId) };
			}

			return result;
		}

		private static bool TryReadLocation(string value, out string address, out string point)
		{
			address = null;
			point = null;

			try
			{
				using var reader = XmlReader.Create(new StringReader(value), new XmlReaderSettings
				{
					DtdProcessing = DtdProcessing.Prohibit,
					XmlResolver = null,
					MaxCharactersInDocument = 65536
				});
				var document = XDocument.Load(reader);
				foreach (var location in document.Descendants(Geopriv + "location-info"))
				{
					var civic = location.Element(Civic + "civicAddress");
					if (civic != null && address == null)
					{
						address = FirstText((string)civic.Element(Civic + "LOC"), string.Join(" ",
							new[] { "HNO", "HNS", "PRD", "POD", "RD", "STS", "A3", "A1", "PC", "country" }
								.Select(part => (string)civic.Element(Civic + part)).Where(part => !string.IsNullOrWhiteSpace(part))));
					}

					var gmlPoint = location.Element(Gml + "Point");
					if ((string)gmlPoint?.Attribute("srsName") != "urn:ogc:def:crs:EPSG::4326")
						continue;
					var coordinates = ((string)gmlPoint.Element(Gml + "pos"))?.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
					if (point == null && TryCoordinates(coordinates, out var latitude, out var longitude))
						point = FormattableString.Invariant($"{latitude:R},{longitude:R}");
				}
			}
			catch (XmlException)
			{
				return false;
			}

			return address != null || point != null;
		}

		private static string WriteLocation(string id, string address, string coordinates)
		{
			var info = new XElement(Geopriv + "location-info");
			if (TryCoordinates(coordinates?.Split(','), out var latitude, out var longitude))
				info.Add(new XElement(Gml + "Point", new XAttribute("srsName", "urn:ogc:def:crs:EPSG::4326"),
					new XElement(Gml + "pos", FormattableString.Invariant($"{latitude:R} {longitude:R}"))));
			if (!string.IsNullOrWhiteSpace(address))
				info.Add(new XElement(Civic + "civicAddress", new XElement(Civic + "LOC", address)));
			if (!info.HasElements)
				return null;

			return new XElement(Pidf + "presence", new XAttribute("entity", id),
				new XElement(Pidf + "tuple", new XAttribute("id", "incident"),
					new XElement(Pidf + "status", new XElement(Geopriv + "geopriv", info, new XElement(Geopriv + "usage-rules")))))
				.ToString(SaveOptions.DisableFormatting);
		}

		private static bool TryCoordinates(string[] parts, out double latitude, out double longitude)
		{
			latitude = longitude = 0;
			return parts?.Length == 2 &&
				double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out latitude) &&
				double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out longitude) &&
				latitude is >= -90 and <= 90 && longitude is >= -180 and <= 180;
		}

		private static bool HasPrologue(JsonElement value, HashSet<string> agencyIds = null)
		{
			var agency = Text(Member(value, "updatedByAgencyReference"), "$ref");
			return !string.IsNullOrWhiteSpace(Text(value, "$id")) && HasTimestamp(value, "lastUpdateTimeStamp") &&
				!string.IsNullOrWhiteSpace(agency) && (agencyIds == null || agencyIds.Contains(agency));
		}

		private static bool HasTimestamp(JsonElement value, string name)
		{
			var timestamp = Member(value, name);
			return timestamp.ValueKind == JsonValueKind.String && timestamp.TryGetDateTimeOffset(out _);
		}

		private static bool TryResolve(JsonElement root, JsonElement incident, string referenceName, string componentName,
			HashSet<string> agencyIds, out List<JsonElement> resolved)
		{
			resolved = new List<JsonElement>();
			var references = Member(incident, referenceName);
			if (references.ValueKind == JsonValueKind.Undefined)
				return true;
			if (references.ValueKind != JsonValueKind.Array)
				return false;

			var indexed = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
			foreach (var component in Components(root, componentName))
			{
				if (!HasPrologue(component, agencyIds) || !indexed.TryAdd(Text(component, "$id"), component))
					return false;
			}

			var seen = new HashSet<string>(StringComparer.Ordinal);
			foreach (var reference in references.EnumerateArray())
			{
				var id = Text(reference, "$ref");
				if (id == null || !indexed.TryGetValue(id, out var component) || !seen.Add(id))
					return false;
				resolved.Add(component);
			}
			return true;
		}

		private static bool HasDuplicateProperties(JsonElement value)
		{
			if (value.ValueKind == JsonValueKind.Array)
				return value.EnumerateArray().Any(HasDuplicateProperties);
			if (value.ValueKind != JsonValueKind.Object)
				return false;

			var names = new HashSet<string>(StringComparer.Ordinal);
			return value.EnumerateObject().Any(property => !names.Add(property.Name) || HasDuplicateProperties(property.Value));
		}

		private static JsonElement Member(JsonElement value, string name)
			=> value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var member) ? member : default;

		private static string Text(JsonElement value, string name)
		{
			var member = Member(value, name);
			return member.ValueKind == JsonValueKind.String ? member.GetString() : null;
		}

		private static IEnumerable<JsonElement> Components(JsonElement value, string name)
		{
			var member = Member(value, name);
			return member.ValueKind == JsonValueKind.Array ? member.EnumerateArray().ToArray() : Array.Empty<JsonElement>();
		}

		private static bool HasStringArray(JsonElement value, string name)
			=> Member(value, name).ValueKind == JsonValueKind.Array &&
				Components(value, name).All(item => item.ValueKind == JsonValueKind.String);

		private static string ComponentId(int callId, string component, string agencyId)
			=> FormattableString.Invariant($"{ComponentPrefix}{callId:D10}{component}:{agencyId}");

		private static Dictionary<string, object> Prologue(string id, string agencyId, string timestamp)
			=> new() { ["$id"] = id, ["lastUpdateTimeStamp"] = timestamp, ["updatedByAgencyReference"] = Reference(agencyId) };

		private static Dictionary<string, string> Reference(string id) => new() { ["$ref"] = id };

		private static void AddText(Dictionary<string, object> value, string name, string text)
		{
			if (IsShareable(text))
				value[name] = text;
		}

		private static void AddNote(List<Dictionary<string, object>> notes, string id, string agencyId, string timestamp, string html)
		{
			if (!IsShareable(html))
				return;
			var sanitized = StringHelpers.SanitizeHtmlForStorage(html);
			if (string.IsNullOrWhiteSpace(sanitized))
				return;

			var note = Prologue(id, agencyId, timestamp);
			note["notesActionComments"] = sanitized;
			notes.Add(note);
		}

		private static string FirstText(string preferred, string fallback) =>
			!string.IsNullOrWhiteSpace(preferred) ? preferred : !string.IsNullOrWhiteSpace(fallback) ? fallback : null;

		private static string PlainText(string value)
			=> IsShareable(value) ? StringHelpers.StripHtmlTagsCharArray(value).Trim() : null;

		private static bool IsShareable(string value)
			=> !string.IsNullOrWhiteSpace(value) && !ProtectedDataEnvelope.HasEnvelopePrefix(value) && value != ProtectedDataEnvelope.RedactionValue;
	}
}
