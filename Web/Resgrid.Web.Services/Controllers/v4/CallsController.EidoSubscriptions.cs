using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Resgrid.Config;
using Resgrid.Model;
using Resgrid.Providers.Claims;
using Resgrid.Web.Services.Attributes;

namespace Resgrid.Web.Services.Controllers.v4
{
	public partial class CallsController
	{
		private const int MaximumEidoSubscriptions = 8;
		private const int MaximumSubscriptionSeconds = 600;
		private const int MaximumSocketMessageBytes = 16384;
		private static readonly string[] EidoSubprotocols = { "emergency-ent1.1", "emergency-ent1.0" };

		/// <summary>Streams changes to authorized local incidents over the NENA subscribe/notify protocol.</summary>
		[HttpGet("~/IncidentData/subscribe")]
		[Authorize(Policy = ResgridResources.Call_View)]
		[DepartmentApiKeyScope(DepartmentApiKeyScopes.CallsRead)]
		public async Task<IActionResult> SubscribeEido()
		{
			if (!EidoConveyanceConfig.SubscriptionsEnabled || !CanUseEido() || !HttpContext.WebSockets.IsWebSocketRequest)
				return NotFound();

			var protocol = EidoSubprotocols.FirstOrDefault(HttpContext.WebSockets.WebSocketRequestedProtocols.Contains);
			if (protocol == null)
				return BadRequest("Offer a supported emergency-ent WebSocket subprotocol.");

			using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(HttpContext.RequestAborted);
			lifetime.CancelAfter(TimeSpan.FromMinutes(15));
			var token = lifetime.Token;
			using var socket = await HttpContext.WebSockets.AcceptWebSocketAsync(protocol);
			using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
			var subscriptions = new Dictionary<string, EidoSubscription>(StringComparer.Ordinal);
			var received = ReceiveEidoMessageAsync(socket, token);
			var tick = timer.WaitForNextTickAsync(token).AsTask();
			try
			{
				while (socket.State == WebSocketState.Open)
				{
					await Task.WhenAny(received, tick);
					if (received.IsCompleted)
					{
						using var message = await received;
						if (message == null)
							break;
						await HandleEidoMessageAsync(socket, subscriptions, message.RootElement, token);
						received = ReceiveEidoMessageAsync(socket, token);
					}

					if (tick.IsCompleted)
					{
						if (!await tick)
							break;
						await SendIncidentChangesAsync(socket, subscriptions, token);
						tick = timer.WaitForNextTickAsync(token).AsTask();
					}
				}
			}
			catch (OperationCanceledException) when (token.IsCancellationRequested) { }
			catch (WebSocketException) { }
			catch (JsonException)
			{
				if (socket.State == WebSocketState.Open)
					await socket.CloseOutputAsync(WebSocketCloseStatus.InvalidPayloadData, "Invalid JSON", token);
			}
			finally
			{
				await lifetime.CancelAsync();
				try
				{
					using var remaining = await received;
				}
				catch (Exception error) when (error is OperationCanceledException or WebSocketException or JsonException) { }

				if (socket.State == WebSocketState.CloseReceived && !HttpContext.RequestAborted.IsCancellationRequested)
					await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", HttpContext.RequestAborted);
			}

			return new EmptyResult();
		}

		private async Task HandleEidoMessageAsync(WebSocket socket, Dictionary<string, EidoSubscription> subscriptions,
			JsonElement root, CancellationToken token)
		{
			if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 1)
				throw new JsonException();

			var message = root.EnumerateObject().First();
			var body = message.Value;
			if (body.ValueKind != JsonValueKind.Object || body.EnumerateObject().Select(item => item.Name).Distinct().Count() !=
				body.EnumerateObject().Count())
				throw new JsonException();

			var requestId = MessageText(body, "requestId");
			var subId = MessageText(body, "subscriptionId");
			switch (message.Name)
			{
				case "subscribe":
					await SubscribeIncidentAsync(socket, subscriptions, body, requestId, subId, token);
					break;
				case "unsubscribe":
					var status = requestId == null || subId == null ? 400 : subscriptions.Remove(subId) ? 200 : 481;
					await SendEidoStatusAsync(socket, "unsubscribeResponse", requestId, status, token, subId);
					break;
				case "eventResponse":
					var transaction = MessageText(body, "transactionId");
					var pending = subscriptions.Values.FirstOrDefault(sub => sub.Transaction != null && sub.Transaction == transaction);
					if (pending != null)
					{
						if (MessageNumber(body, "statusCode") == 200)
							pending.Transaction = null;
						else
							pending.ExpiresAt = DateTimeOffset.MinValue;
					}
					break;
				case "terminateResponse":
					break;
				default:
					await SendEidoStatusAsync(socket, "response", requestId, 501, token);
					break;
			}
		}

		private async Task SubscribeIncidentAsync(WebSocket socket, Dictionary<string, EidoSubscription> subscriptions,
			JsonElement body, string requestId, string subId, CancellationToken token)
		{
			const string response = "subscribeResponse";
			var requestedExpiry = MessageNumber(body, "expires");
			var minRate = MessageNumber(body, "minRate");
			var maxRate = MessageNumber(body, "maxRate");
			if (requestId == null || requestedExpiry is < 1 || minRate is < 1 || maxRate is < 1 ||
				(minRate.HasValue && maxRate.HasValue && minRate.Value < maxRate.Value))
			{
				await SendEidoStatusAsync(socket, response, requestId, 400, token);
				return;
			}

			var expires = Math.Min(requestedExpiry ?? MaximumSubscriptionSeconds, MaximumSubscriptionSeconds);
			if (minRate.HasValue)
				minRate = Math.Max(2, minRate.Value);
			if (subId != null)
			{
				if (body.EnumerateObject().Any(property => property.Name is not ("requestId" or "subscriptionId" or "expires")))
				{
					await SendEidoStatusAsync(socket, response, requestId, 400, token);
					return;
				}

				if (!subscriptions.TryGetValue(subId, out var subscription) || subscription.ExpiresAt <= DateTimeOffset.UtcNow)
				{
					await SendEidoStatusAsync(socket, response, requestId, 481, token);
					return;
				}

				subscription.ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(expires);
				await SendEidoStatusAsync(socket, response, requestId, 200, token, subId, expires,
					subscription.MinRate, subscription.MaxRate);
				return;
			}

			var media = MessageText(body, "requestAccepts");
			var callId = LocalCallId(MessageText(body, "incidentId"), Ng911Config.ElementId);
			if (MessageText(body, "requestType") != "EIDO" || MessageText(body, "requestSubType") != "single" ||
				!callId.HasValue || body.TryGetProperty("qualFilter", out _) || body.TryGetProperty("unitId", out _) ||
				body.TryGetProperty("qualFilterEvalPeriod", out _))
			{
				await SendEidoStatusAsync(socket, response, requestId, 400, token);
				return;
			}

			if (media == null || !AcceptsEido(new[] { media }))
			{
				await SendEidoStatusAsync(socket, response, requestId, 406, token);
				return;
			}

			if (subscriptions.Count >= MaximumEidoSubscriptions)
			{
				await SendEidoStatusAsync(socket, response, requestId, 503, token);
				return;
			}

			var result = await ReadEidoAsync(callId.Value, negotiate: false, setResponseHeaders: false);
			if (result is not ContentResult content)
			{
				await SendEidoStatusAsync(socket, response, requestId, (result as StatusCodeResult)?.StatusCode ?? 500, token);
				return;
			}

			subId = Guid.NewGuid().ToString("D");
			var created = new EidoSubscription(callId.Value, DateTimeOffset.UtcNow.AddSeconds(expires), minRate, maxRate);
			subscriptions.Add(subId, created);
			await SendEidoStatusAsync(socket, response, requestId, 200, token, subId, expires, minRate, maxRate);
			await SendEidoSnapshotAsync(socket, subId, created, content.Content, token);
		}

		private async Task SendIncidentChangesAsync(WebSocket socket, Dictionary<string, EidoSubscription> subscriptions,
			CancellationToken token)
		{
			var now = DateTimeOffset.UtcNow;
			foreach (var pair in subscriptions.ToArray())
			{
				var sub = pair.Value;
				if (sub.ExpiresAt <= now || (sub.Transaction != null && now - sub.LastSent > TimeSpan.FromSeconds(10)))
				{
					await TerminateEidoSubscriptionAsync(socket, subscriptions, pair.Key, token);
					continue;
				}

				if (sub.Transaction != null || now - sub.LastSent < TimeSpan.FromSeconds(sub.MaxRate ?? 0))
					continue;

				var result = await ReadEidoAsync(sub.CallId, negotiate: false, setResponseHeaders: false);
				if (result is not ContentResult content)
				{
					await TerminateEidoSubscriptionAsync(socket, subscriptions, pair.Key, token);
					continue;
				}

				var force = sub.MinRate.HasValue && now - sub.LastSent >= TimeSpan.FromSeconds(sub.MinRate.Value);
				await SendEidoSnapshotAsync(socket, pair.Key, sub, content.Content, token, force);
			}
		}

		private static async Task SendEidoSnapshotAsync(WebSocket socket, string subscriptionId,
			EidoSubscription subscription, string content, CancellationToken token, bool force = false)
		{
			using var snapshot = JsonDocument.Parse(content);
			var timestamp = snapshot.RootElement.GetProperty("lastUpdateTimeStamp").GetRawText();
			var comparison = content.Replace($"\"lastUpdateTimeStamp\":{timestamp}", "\"lastUpdateTimeStamp\":null", StringComparison.Ordinal);
			if (!force && comparison == subscription.LastSnapshot)
				return;

			var transaction = Guid.NewGuid().ToString("D");
			await SendEidoMessageAsync(socket, "event", new
			{
				subscriptionId,
				transactionId = transaction,
				notification = new[] { snapshot.RootElement }
			}, token);
			subscription.LastSnapshot = comparison;
			subscription.LastSent = DateTimeOffset.UtcNow;
			subscription.Transaction = transaction;
		}

		private static Task TerminateEidoSubscriptionAsync(WebSocket socket, Dictionary<string, EidoSubscription> subscriptions,
			string subscriptionId, CancellationToken token)
		{
			subscriptions.Remove(subscriptionId);
			return SendEidoMessageAsync(socket, "terminate", new { requestId = Guid.NewGuid().ToString("D"), subscriptionId }, token);
		}

		private static async Task<JsonDocument> ReceiveEidoMessageAsync(WebSocket socket, CancellationToken token)
		{
			var buffer = new byte[4096];
			using var message = new MemoryStream();
			WebSocketReceiveResult frame;
			do
			{
				frame = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), token);
				if (frame.MessageType == WebSocketMessageType.Close)
					return null;
				if (frame.MessageType != WebSocketMessageType.Text || message.Length + frame.Count > MaximumSocketMessageBytes)
					throw new JsonException();

				message.Write(buffer, 0, frame.Count);
			} while (!frame.EndOfMessage);

			return JsonDocument.Parse(message.ToArray(), new JsonDocumentOptions { MaxDepth = 16 });
		}

		private static Task SendEidoMessageAsync(WebSocket socket, string type, object body, CancellationToken token)
		{
			var bytes = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object> { [type] = body });
			return socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, token);
		}

		private static Task SendEidoStatusAsync(WebSocket socket, string type, string requestId, int statusCode,
			CancellationToken token, string subscriptionId = null, int? expires = null, int? minRate = null, int? maxRate = null)
		{
			var fields = new Dictionary<string, object>
			{
				["statusCode"] = statusCode,
				["statusText"] = statusCode switch
				{
					481 => "Subscription does not exist",
					501 => "Not implemented",
					_ => ReasonPhrases.GetReasonPhrase(statusCode)
				}
			};
			if (requestId != null) fields["requestId"] = requestId;
			if (subscriptionId != null) fields["subscriptionId"] = subscriptionId;
			if (expires.HasValue) fields["expires"] = expires.Value;
			if (minRate.HasValue) fields["minRate"] = minRate.Value;
			if (maxRate.HasValue) fields["maxRate"] = maxRate.Value;
			return SendEidoMessageAsync(socket, type, fields, token);
		}

		private static string MessageText(JsonElement body, string name)
			=> body.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String &&
				value.GetString() is { Length: > 0 and <= 2048 } text ? text : null;

		private static int? MessageNumber(JsonElement body, string name)
			=> body.TryGetProperty(name, out var value)
				? value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : -1
				: null;

		private sealed class EidoSubscription(int callId, DateTimeOffset expiresAt, int? minRate, int? maxRate)
		{
			public int CallId { get; } = callId;
			public DateTimeOffset ExpiresAt { get; set; } = expiresAt;
			public int? MinRate { get; } = minRate;
			public int? MaxRate { get; } = maxRate;
			public DateTimeOffset LastSent { get; set; }
			public string LastSnapshot { get; set; }
			public string Transaction { get; set; }
		}
	}
}
