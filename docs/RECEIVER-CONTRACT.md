# Receiver contract

This is a summary for implementers. The authoritative version is File Connector's [receiver integration document](https://northboundsoftwaregroup.com/file-connector/docs/receiver.html); if they differ, that document wins.

## Request

| Part | Rule | Sample's answer if wrong |
|---|---|---|
| Method and body | `POST` of the raw file bytes (not multipart, JSON or base64) | — |
| `Authorization` | `Bearer <token>`, one value. Authenticate before reading data; take the account from the credential | `401` |
| `X-Delivery-Id` | One value, canonical lowercase D-format UUID (`c1389d86-5fb2-4b0a-b317-383b22103364`) | `400` |
| `X-Content-SHA256` | One value, 64 lowercase hex characters | `400` |
| `X-File-Name` | One value matching `[A-Za-z0-9][A-Za-z0-9._-]{0,119}`; no trailing dot, no `.ready` suffix, no Windows device stem (`CON`, `PRN`, `AUX`, `NUL`, `COM1`–`COM9`, `LPT1`–`LPT9`). **Metadata only: never a storage path** | `400` |
| `Content-Type` | `application/octet-stream` | `415` |
| `Content-Length` | Present, 0 to 10 MiB (10,485,760 bytes) | `411` / `413` |
| Body | Exactly `Content-Length` bytes whose SHA-256 is the declared one. Hash what you received; don't trust the header | `400` |

## Response

Only after the delivery is durably stored: `200`, `Content-Type: application/json`, at most 4,096 bytes:

```json
{
  "deliveryId": "c1389d86-5fb2-4b0a-b317-383b22103364",
  "sha256": "fa5959e17d78f3173ad130e50fe87904375c519b4a506c1d3057d67d21b9ae16",
  "length": 13,
  "sourceName": "report-0001.csv",
  "deduplicated": false
}
```

The sender compares the first four fields exactly. `deduplicated` is for you. An empty `202` or `204`, a "queued" answer, or a wrong file name is **not** acceptance.

## What the sender does with your answer

| Your answer | Sender |
|---|---|
| `200` with a matching receipt | Marks the file delivered |
| Connection failure, timeout, `5xx`, `408`, `425`, `429` | Retries with jittered backoff (1 s rising to 30 s by default), with no retry-count limit by default |
| Other `3xx` or `4xx`, TLS failure | Quarantines the file until someone fixes the cause and authorizes one retry |
| `200` with a malformed or mismatching receipt | Doesn't acknowledge; quarantines after two such answers |

So: answer `503` (or `507`) when storage is temporarily unavailable, and `4xx` only for requests that will never succeed. Don't redirect the endpoint. The sender's default request timeout is 10 seconds (configurable up to 120); keep acceptance well inside it.
