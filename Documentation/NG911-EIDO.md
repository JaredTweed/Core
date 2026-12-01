# NG9-1-1 EIDO exchange

Resgrid can import EIDO 1.0 incident snapshots and call-transfer documents into its pending call queue. It can export locally originated calls as EIDO documents. Import uses the existing call creation rules, including department field requirements and protected-data checks. A dispatcher reviews the pending record before dispatching it.

## Configure

Set these Resgrid configuration values on the API server. Restart the API after changing them.

| Environment variable | Value |
| --- | --- |
| `RESGRID:Ng911Config:DepartmentId` | ID of the department permitted to use the endpoints. The default is `0`, which disables the endpoints. |
| `RESGRID:Ng911Config:AgencyId` | Assigned agency identifier, for example `dispatch.example.org`. |
| `RESGRID:Ng911Config:ElementId` | Assigned element identifier, for example `cad.example.org`. Keep this identity stable across deployments because it is part of each exported incident identifier. |
| `RESGRID:Ng911Config:AgencyType` | Agency type from the NENA/IANA responder registry, for example `fire`. |
| `RESGRID:Ng911Config:IncidentTypeMap` | JSON object mapping local call types to NENA common incident codes, for example `{"Structure Fire":"FSTRU"}`. An unmapped call exports as `TROUBLE` (unknown type). |

Use a department API key supplied in `X-Resgrid-ApiKey` or a bearer token for an authorized user in the configured department. The credentials require call-create permissions to import and call-read permissions to export. User sessions remain subject to dispatch group visibility. System API keys, service accounts, and BigBoard sessions are outside this integration.

## Import into the pending queue

Send the document body to `POST /api/v4/Calls/Eido` as `application/emergency.eido+json` or `application/json`. The request limit is 1 MiB.

The import stores the tracking identifier as the external identifier, the incident number or call type when available, and the supported incident location, incident or call notes, and a telephone callback from the selected call. A local call type must match one configured in Resgrid. Priority uses the department default. Caller and routing locations by value appear in notes so a dispatcher can distinguish them from the incident location.

A successful request returns the normal Resgrid call creation response with the new call ID. Resgrid retains a department-scoped receipt with the saved call ID so redelivery continues to return the same ID. A retry during processing returns HTTP 409. An unavailable receipt store prevents imports and returns HTTP 503. Snapshots for an existing tracking ID return the original call ID. This endpoint is for initial intake. Changes to an already imported call are handled in Resgrid.

## Export

Request `GET /api/v4/Calls/{callId}/Eido` to export a local call. Send `Accept: application/emergency.eido+json; version=1`. Omitting the header defaults to version 1. Incompatible media or major versions return HTTP 406.

The snapshot includes the local identifiers, type, state, priority, call narrative, call summary note, and a PIDF-LO location from the call's civic text or WGS84 point. Resgrid stamps the snapshot at export. Export is disabled for departments enforcing Advanced Data Protection and for incidents originated by external EIDO senders. Responses are marked `no-store`.

## Standards coverage

The import and export support the EIDO 1.0 fields mapped above. The import projects those fields into a call. A complete or lossless EIDO archive would require separate storage and full schema and registry validation. Senders resolve primary incident locations by reference before submitting a supported by-value location. The import was verified against the published NENA call-transfer example. [NENA EIDO sample](https://github.com/NENA911/EIDO-JSON/tree/1ea5750ba2ef4ea3ec5726222e8bf571d68b1d32/Samples)
