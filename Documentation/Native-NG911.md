# Native NG9-1-1 location validation

Resgrid can validate a structured civic address against a public safety agency's NG9-1-1 Location Validation Function (LVF). The API sends a LoST `findService` query for the emergency service with civic validation enabled. It returns the LVF's valid, invalid, and unchecked field names. This operation does not create a call or request dispatch. [NENA i3 standard](https://www.nena.org/page/Standards) · [RFC 5222](https://www.rfc-editor.org/rfc/rfc5222.html#section-8.3.5)

Set these API server configuration fields and restart the API.

| Environment variable | Value |
| --- | --- |
| `RESGRID:NativeNg911Config:DepartmentId` | Resgrid department authorized to use the LVF. The default is `0`, which disables the API. |
| `RESGRID:NativeNg911Config:LocationValidationUrl` | Agency-provided HTTPS LoST endpoint. |
| `RESGRID:NativeNg911Config:ClientCertificatePath` | Location of the agency-issued PKCS#12 client credential when the endpoint requires mutual TLS. |
| `RESGRID:NativeNg911Config:ClientCertificatePassword` | Password for the PKCS#12 credential when it is encrypted. Supply this as a deployment secret. |

The platform trust store must trust the LVF server's certificate chain. Resgrid sends addresses only to the configured endpoint and leaves HTTP redirects to the agency's LoST infrastructure. Departments enforcing Advanced Data Protection require a separate egress policy before using the endpoint.

An authorized CAD operator with call-create permission can post a JSON object to `POST /api/v4/NativeNg911/ValidateLocation`. Use civic element names and an uppercase two-letter country code. For example, `{"country":"CA","A1":"MB","A3":"Winnipeg","HNO":"123","RD":"Main","STS":"ST"}`.

The response reports `valid`, `invalid`, `partial`, or `notFound`. Invalid and partial results retain the LVF field assessments for review. An unavailable or malformed LVF response produces HTTP 502, and an upstream timeout produces HTTP 504.

This integration covers CAD-side civic address validation. Use an agency-provided test endpoint and certificates to verify connectivity and the agency's address profile before enabling it for operational use.
