# NG9-1-1 CAD-to-CAD exchange

The Incident Data API uses the same EIDO document and settings as the [Resgrid EIDO API](NG911-EIDO.md).

| Endpoint | Use |
| --- | --- |
| `GET /IncidentData/Versions` | Discover the supported Incident Data API version. |
| `GET /IncidentData/v1/incidents/{incidentId}` | Retrieve a local snapshot by the tracking identifier in the exported object's `$id`. |
| `GET /IncidentData/v1/references/{incidentId}` | Receive a stable one-use reference URL as plain text. |
| `GET {reference URL}` | Redeem the URL once using the credential that requested it. |

Send `Accept: application/emergency.eido+json; version=1` for retrieval or redemption. Direct retrieval defaults to version 1 when the header is omitted. Redemption requires the header. Incompatible media or major versions return HTTP 406.

For one-use references, set `RESGRID:EidoConveyanceConfig:PublicBaseUrl` to the external HTTPS base URL and `RESGRID:EidoConveyanceConfig:ReferenceSigningKey` to a deployment secret consisting of at least 32 random bytes encoded in base64. Share the same key across API replicas. The reference is bound to the authenticated user or department API key. Resgrid checks call visibility again at redemption and records a durable single-use receipt before returning the snapshot.

## Subscribe to an incident

Set `RESGRID:EidoConveyanceConfig:SubscriptionsEnabled` to `true` and restart the API to enable `wss://{host}/IncidentData/subscribe`. Offer `emergency-ent1.1` or `emergency-ent1.0` and use the same Resgrid credentials as retrieval.

Send a `subscribe` message with `requestType` set to `EIDO`, `requestSubType` set to `single`, the incident tracking identifier, and `requestAccepts` set to `application/emergency.eido+json; version=1`. A successful subscription sends the current EIDO and subsequent changes to the incident. Acknowledge each event with an `eventResponse` containing the transaction ID and status 200. Send a fresh request ID and the subscription ID to renew, or send an `unsubscribe` message to stop receiving events.

Resgrid allows up to eight subscriptions per connection, checks for changes every two seconds, and limits subscriptions to ten minutes per renewal. The connection closes after fifteen minutes. Subscribers can reconnect and reestablish subscriptions.

The HTTP and WebSocket endpoints use Resgrid credentials and local department authorization. Additional subscription modes, incoming synchronization, unsolicited notifications, and deployment-specific NG9-1-1 PKI and data rights remain open. [NENA Incident Data API schema](https://github.com/NENA911/EIDO-Conveyance-Incident-Data-API) · [NENA conveyance standard](https://www.nena.org/news/693213/NENA-Standard-for-the-Conveyance-of-EIDO-Now-Available.htm)
