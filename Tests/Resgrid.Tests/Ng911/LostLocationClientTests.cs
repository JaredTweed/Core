using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;
using NUnit.Framework;
using Resgrid.Web.Services.ApplicationCore.Ng911;

namespace Resgrid.Tests.Ng911
{
	[TestFixture]
	public class LostLocationClientTests
	{
		private static readonly XNamespace Lost = "urn:ietf:params:xml:ns:lost1";
		private static readonly XNamespace Civic = "urn:ietf:params:xml:ns:pidf:geopriv10:civicAddr";
		private static readonly Uri Endpoint = new("https://lvf.example.org/lost");
		private static readonly Dictionary<string, string> Address = new()
		{
			["country"] = "CA",
			["A3"] = "Winnipeg",
			["RD"] = "N & S"
		};

		[TestCase("country A3 RD", null, "valid")]
		[TestCase("country A3", "RD", "invalid")]
		[TestCase("country A3", null, "partial")]
		public async Task Sends_an_i3_LoST_query_and_understands_validation_results(string valid, string invalid, string status)
		{
			using var http = new HttpClient(new Handler(async request =>
			{
				Assert.That(request.RequestUri, Is.EqualTo(Endpoint));
				Assert.That(request.Method, Is.EqualTo(HttpMethod.Post));
				Assert.That(request.Content.Headers.ContentType?.MediaType, Is.EqualTo("application/lost+xml"));
				var query = XElement.Parse(await request.Content.ReadAsStringAsync());
				var location = query.Element(Lost + "location");
				Assert.That((string)query.Attribute("validateLocation"), Is.EqualTo("true"));
				Assert.That((string)query.Element(Lost + "service"), Is.EqualTo("urn:service:sos"));
				Assert.That((string)location.Element(Civic + "civicAddress").Element(Civic + "RD"), Is.EqualTo("N & S"));
				return Response(new XElement(Lost + "findServiceResponse",
					new XElement(Lost + "locationValidation", new XElement(Lost + "valid", valid),
						invalid == null ? null : new XElement(Lost + "invalid", invalid)),
					new XElement(Lost + "locationUsed", new XAttribute("id", (string)location.Attribute("id")))).ToString());
			}));

			var result = await new LostLocationClient(http).ValidateAsync(Endpoint, Address, CancellationToken.None);
			Assert.That(result.Status, Is.EqualTo(status));
			Assert.That(result.Valid, Does.Contain("country"));
			if (status == "partial")
				Assert.That(result.Unchecked, Does.Contain("RD"));
		}

		[Test]
		public void Rejects_a_response_for_another_location()
		{
			using var http = new HttpClient(new Handler(_ => Task.FromResult(Response(
				"<findServiceResponse xmlns=\"urn:ietf:params:xml:ns:lost1\"><locationUsed id=\"other\"/></findServiceResponse>"))));

			Assert.ThrowsAsync<FormatException>(() => new LostLocationClient(http).ValidateAsync(Endpoint, Address, CancellationToken.None));
		}

		[Test]
		public void Rejects_a_response_with_a_DTD()
		{
			using var http = new HttpClient(new Handler(_ => Task.FromResult(Response(
				"<!DOCTYPE errors [<!ENTITY field 'value'>]><errors xmlns=\"urn:ietf:params:xml:ns:lost1\"/>"))));

			Assert.ThrowsAsync<XmlException>(() => new LostLocationClient(http).ValidateAsync(Endpoint, Address, CancellationToken.None));
		}

		[Test]
		public void Rejects_unknown_fields_and_XML_control_characters()
		{
			Assert.That(LostLocationClient.IsValidAddress(Address), Is.True);
			Assert.That(LostLocationClient.IsValidAddress(new Dictionary<string, string> { ["country"] = "CA", ["url"] = "example" }), Is.False);
			Assert.That(LostLocationClient.IsValidAddress(new Dictionary<string, string> { ["country"] = "CA", ["RD"] = "Main\0Street" }), Is.False);
		}

		private static HttpResponseMessage Response(string xml) => new(HttpStatusCode.OK)
		{
			Content = new StringContent(xml, Encoding.UTF8, "application/lost+xml")
		};

		private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
		{
			protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
				=> respond(request);
		}
	}
}
