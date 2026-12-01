using System;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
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
		public async Task Eido_subscription_sends_the_snapshot_and_a_change_then_accepts_unsubscribe()
		{
			var originalDepartment = Ng911Config.DepartmentId;
			var originalElement = Ng911Config.ElementId;
			var originalAgency = Ng911Config.AgencyId;
			var originalAgencyType = Ng911Config.AgencyType;
			var originalEnabled = EidoConveyanceConfig.SubscriptionsEnabled;
			using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
			try
			{
				Ng911Config.DepartmentId = DepartmentId;
				Ng911Config.ElementId = "cad.example.org";
				Ng911Config.AgencyId = "dispatch.example.org";
				Ng911Config.AgencyType = "fire";
				EidoConveyanceConfig.SubscriptionsEnabled = true;
				var call = new Call { CallId = 700, DepartmentId = DepartmentId, Name = "Structure fire" };
				_saved.Add(call);
				var controller = Controller(null);
				using var socket = new TestEidoSocket();
				var feature = new TestEidoSocketFeature(socket);
				controller.HttpContext.Features.Set<IHttpWebSocketFeature>(feature);
				controller.Request.Headers["Sec-WebSocket-Protocol"] = "emergency-ent1.0, emergency-ent1.1";
				controller.HttpContext.RequestAborted = deadline.Token;
				var running = controller.SubscribeEido();
				feature.SubProtocol.Should().Be("emergency-ent1.1");

				socket.ClientSend(new
				{
					subscribe = new
					{
						requestId = "subscribe-test",
						requestType = "EIDO",
						requestSubType = "single",
						requestAccepts = "application/emergency.eido+json; version=1",
						incidentId = EidoDocument.IncidentId(700, Ng911Config.ElementId),
						expires = 60
					}
				});
				using var reply = await socket.ClientReceiveAsync(deadline.Token);
				var response = reply.RootElement.GetProperty("subscribeResponse");
				response.GetProperty("statusCode").GetInt32().Should().Be(200);
				var subscriptionId = response.GetProperty("subscriptionId").GetString();

				using var first = await socket.ClientReceiveAsync(deadline.Token);
				var initialEvent = first.RootElement.GetProperty("event");
				initialEvent.GetProperty("subscriptionId").GetString().Should().Be(subscriptionId);
				initialEvent.GetProperty("notification")[0].GetProperty("incidentComponent")
					.GetProperty("incidentStatusCommonRegistryText")[0].GetString().Should().Be("Active");
				call.State = (int)CallStates.Cancelled;
				socket.ClientSend(new { eventResponse = new { transactionId = initialEvent.GetProperty("transactionId").GetString(), statusCode = 200 } });

				using var second = await socket.ClientReceiveAsync(deadline.Token);
				second.RootElement.GetProperty("event").GetProperty("notification")[0].GetProperty("incidentComponent")
					.GetProperty("incidentStatusCommonRegistryText")[0].GetString().Should().Be("Cancelled");
				socket.ClientSend(new { unsubscribe = new { requestId = "unsubscribe-test", subscriptionId } });
				using var removed = await socket.ClientReceiveAsync(deadline.Token);
				removed.RootElement.GetProperty("unsubscribeResponse").GetProperty("statusCode").GetInt32().Should().Be(200);

				socket.ClientClose();
				(await running.WaitAsync(deadline.Token)).Should().BeOfType<EmptyResult>();
			}
			finally
			{
				await deadline.CancelAsync();
				Ng911Config.DepartmentId = originalDepartment;
				Ng911Config.ElementId = originalElement;
				Ng911Config.AgencyId = originalAgency;
				Ng911Config.AgencyType = originalAgencyType;
				EidoConveyanceConfig.SubscriptionsEnabled = originalEnabled;
			}
		}

		private sealed class TestEidoSocketFeature(WebSocket socket) : IHttpWebSocketFeature
		{
			public bool IsWebSocketRequest => true;
			public string SubProtocol { get; private set; }

			public Task<WebSocket> AcceptAsync(WebSocketAcceptContext context)
			{
				SubProtocol = context.SubProtocol;
				return Task.FromResult(socket);
			}
		}

		private sealed class TestEidoSocket : WebSocket
		{
			private readonly Channel<byte[]> _incoming = Channel.CreateUnbounded<byte[]>();
			private readonly Channel<byte[]> _outgoing = Channel.CreateUnbounded<byte[]>();
			private WebSocketState _state = WebSocketState.Open;

			public override WebSocketCloseStatus? CloseStatus => null;
			public override string CloseStatusDescription => null;
			public override string SubProtocol => null;
			public override WebSocketState State => _state;

			public void ClientSend(object payload) => _incoming.Writer.TryWrite(JsonSerializer.SerializeToUtf8Bytes(payload));
			public void ClientClose() => _incoming.Writer.TryWrite(Array.Empty<byte>());
			public async Task<JsonDocument> ClientReceiveAsync(CancellationToken token) => JsonDocument.Parse(await _outgoing.Reader.ReadAsync(token));

			public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
			{
				var bytes = await _incoming.Reader.ReadAsync(cancellationToken);
				if (bytes.Length == 0)
				{
					_state = WebSocketState.CloseReceived;
					return new WebSocketReceiveResult(0, WebSocketMessageType.Close, true);
				}
				bytes.CopyTo(buffer.AsSpan());
				return new WebSocketReceiveResult(bytes.Length, WebSocketMessageType.Text, true);
			}

			public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage,
				CancellationToken cancellationToken) => _outgoing.Writer.WriteAsync(buffer.AsSpan().ToArray(), cancellationToken).AsTask();

			public override Task CloseAsync(WebSocketCloseStatus closeStatus, string statusDescription, CancellationToken cancellationToken)
				=> CloseOutputAsync(closeStatus, statusDescription, cancellationToken);

			public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string statusDescription, CancellationToken cancellationToken)
			{
				_state = WebSocketState.Closed;
				return Task.CompletedTask;
			}

			public override void Dispose() => _state = WebSocketState.Closed;
			public override void Abort() => _state = WebSocketState.Aborted;
		}
	}
}
