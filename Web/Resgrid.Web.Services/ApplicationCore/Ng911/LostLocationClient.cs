using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;
using Resgrid.Config;

namespace Resgrid.Web.Services.ApplicationCore.Ng911
{
	/// <summary>Validates structured civic addresses against an agency's LoST Location Validation Function.</summary>
	public sealed class LostLocationClient
	{
		private const string MediaType = "application/lost+xml";
		private static readonly XNamespace Lost = "urn:ietf:params:xml:ns:lost1";
		private static readonly XNamespace Civic = "urn:ietf:params:xml:ns:pidf:geopriv10:civicAddr";
		private static readonly HashSet<string> CivicFields = new(StringComparer.Ordinal)
		{
			"country", "A1", "A2", "A3", "A4", "A5", "A6", "PRD", "POD", "STS", "HNO", "HNS", "LMK",
			"LOC", "NAM", "PC", "BLD", "UNIT", "FLR", "ROOM", "PLC", "PCN", "POBOX", "ADDCODE",
			"RD", "RDSEC", "RDBR", "RDSUBBR", "PRM", "POM", "SEAT"
		};

		private readonly HttpClient _client;

		public LostLocationClient(HttpClient client) => _client = client;

		public static HttpClientHandler CreateHandler()
		{
			var handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false };
			if (!string.IsNullOrWhiteSpace(NativeNg911Config.ClientCertificatePath))
			{
				handler.ClientCertificates.Add(X509CertificateLoader.LoadPkcs12FromFile(
					NativeNg911Config.ClientCertificatePath, NativeNg911Config.ClientCertificatePassword,
					X509KeyStorageFlags.EphemeralKeySet));
			}
			return handler;
		}

		public static bool IsValidAddress(IReadOnlyDictionary<string, string> address)
		{
			if (address == null || address.Count < 2 || !address.TryGetValue("country", out var country) ||
				country?.Length != 2 || !country.All(char.IsAsciiLetterUpper))
				return false;

			try
			{
				return address.All(field => CivicFields.Contains(field.Key) && !string.IsNullOrWhiteSpace(field.Value) &&
					field.Value.Length <= 200 && XmlConvert.VerifyXmlChars(field.Value) != null);
			}
			catch (XmlException)
			{
				return false;
			}
		}

		public async Task<LostLocationValidation> ValidateAsync(Uri endpoint, IReadOnlyDictionary<string, string> address,
			CancellationToken cancellationToken)
		{
			var id = Guid.NewGuid().ToString("N");
			var query = new XElement(Lost + "findService",
				new XAttribute("validateLocation", true),
				new XAttribute("recursive", true),
				new XElement(Lost + "location", new XAttribute("id", id), new XAttribute("profile", "civic"),
					new XElement(Civic + "civicAddress", address.OrderBy(field => field.Key != "country")
						.Select(field => new XElement(Civic + field.Key, field.Value)))),
				new XElement(Lost + "service", "urn:service:sos"));

			using var payload = new StringContent(query.ToString(SaveOptions.DisableFormatting), Encoding.UTF8, MediaType);
			using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = payload };
			request.Headers.Accept.ParseAdd(MediaType);
			using var response = await _client.SendAsync(request, cancellationToken);
			response.EnsureSuccessStatusCode();
			if (!string.Equals(response.Content.Headers.ContentType?.MediaType, MediaType, StringComparison.OrdinalIgnoreCase))
				throw new FormatException("The LVF returned an unexpected media type.");

			using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
			using var reader = XmlReader.Create(stream, new XmlReaderSettings
			{
				Async = true,
				DtdProcessing = DtdProcessing.Prohibit,
				XmlResolver = null,
				MaxCharactersInDocument = 262144
			});
			var result = (await XDocument.LoadAsync(reader, LoadOptions.None, cancellationToken)).Root;
			if (result?.Name == Lost + "errors")
			{
				if (result.Elements().Any(element => element.Name == Lost + "notFound"))
					return new LostLocationValidation("notFound", Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>());
				throw new FormatException("The LVF returned a protocol error.");
			}

			if (result?.Name != Lost + "findServiceResponse" ||
				(string)result.Element(Lost + "locationUsed")?.Attribute("id") != id)
				throw new FormatException("The LVF response did not match the requested location.");

			var validation = result.Element(Lost + "locationValidation");
			if (validation == null)
				throw new FormatException("The LVF response omitted the location validation result.");

			var valid = Fields(validation, "valid");
			var invalid = Fields(validation, "invalid");
			var uncheckedFields = Fields(validation, "unchecked");
			if (valid.Intersect(invalid, StringComparer.Ordinal).Any() ||
				uncheckedFields.Intersect(valid.Concat(invalid), StringComparer.Ordinal).Any())
				throw new FormatException("The LVF response gave conflicting field assessments.");

			uncheckedFields = uncheckedFields.Concat(address.Keys.Except(valid.Concat(invalid), StringComparer.Ordinal))
				.Distinct(StringComparer.Ordinal).ToArray();
			var status = invalid.Length > 0 ? "invalid" : uncheckedFields.Length == 0 ? "valid" : "partial";
			return new LostLocationValidation(status, valid, invalid, uncheckedFields);
		}

		private static string[] Fields(XElement validation, string name)
			=> ((string)validation.Element(Lost + name))?.Split((char[])null, StringSplitOptions.RemoveEmptyEntries)
				?? Array.Empty<string>();
	}

	public sealed record LostLocationValidation(string Status, string[] Valid, string[] Invalid, string[] Unchecked);
}
