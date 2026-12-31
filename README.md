# File Connector receiver sample

A small, MIT-licensed ASP.NET Core service that receives files from [File Connector](https://northboundsoftwaregroup.com/file-connector/?utm_source=github&utm_medium=sample&utm_campaign=fc-acq-1), the Windows agent that moves completed files from your customers' machines to your HTTPS endpoint. It returns the exact receipt the agent checks, stores each delivery once, and turns retries into duplicates instead of second imports.

Use it to see what your side of the integration involves before you decide whether to build a Windows file uploader yourself or license one.

**This repository is the receiving side only.** File Connector itself (the Windows sender) is a separately licensed, compiled product. Its source is not here.

## Who this is for

You sell software, and your customers produce files on Windows PCs that your cloud product needs: measurement exports, POS or back-office exports, scans, instrument or device downloads, nightly CSVs. Today that's a script, FTP, a desktop app that only runs while someone is signed in, or a customer emailing files. You want each file to arrive once, survive outages and restarts, and leave evidence when something goes wrong.

It is probably **not** a fit if your files are larger than 10 MiB, you need macOS or Linux senders, two-way sync, or files that are still being written (see [Limits](docs/LIMITATIONS.md)).

## Five-minute start

Requires the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0). Windows, macOS or Linux.

```powershell
git clone https://github.com/northboundsoftwaregroup/file-connector-receiver-sample
cd file-connector-receiver-sample

# A throwaway test token. The receiver only ever sees its SHA-256.
$env:FC_TEST_TOKEN = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
$env:Receiver__Accounts__0__AccountId = 'vendor-test'
$env:Receiver__Accounts__0__TokenSha256 = [Convert]::ToHexString(
    [Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($env:FC_TEST_TOKEN))).ToLowerInvariant()

dotnet run --project src/ReceiverSample      # listens on http://127.0.0.1:5080
```

In a second PowerShell 7 window, with the same `$env:FC_TEST_TOKEN`:

```powershell
./scripts/Test-ReceiverContract.ps1 -Endpoint http://127.0.0.1:5080/connector/deliver
```

```text
PASS  first delivery returns 200 and the exact receipt
PASS  retry with the same ID returns the same receipt
PASS  same ID with different bytes returns 409
PASS  same ID with a different name returns 409
PASS  wrong token is refused with 401 or 403
PASS  hash that does not match the bytes is refused with 4xx
PASS  empty file is accepted
All contract checks passed.
```

The contract check works against **any** receiver, in any language. Point it at your own endpoint when you build yours.

Then run the real Windows sender against the sample: [docs/WALKTHROUGH.md](docs/WALKTHROUGH.md).

## The contract on one screen

The sender posts the raw bytes of one completed file:

```http
POST /connector/deliver HTTP/1.1
Authorization: Bearer <test token>
Content-Type: application/octet-stream
Content-Length: 13
X-Delivery-Id: c1389d86-5fb2-4b0a-b317-383b22103364
X-Content-SHA256: fa5959e17d78f3173ad130e50fe87904375c519b4a506c1d3057d67d21b9ae16
X-File-Name: report-0001.csv

sku,qty
A1,2
```

Only after the file is durably stored, the receiver answers `200` with:

```json
{"deliveryId":"c1389d86-5fb2-4b0a-b317-383b22103364","sha256":"fa5959e17d78f3173ad130e50fe87904375c519b4a506c1d3057d67d21b9ae16","length":13,"sourceName":"report-0001.csv","deduplicated":false}
```

The sender compares `deliveryId`, `sha256`, `length` and `sourceName` exactly. A retry with the same ID gets the same receipt back. The same ID with different content gets `409`. Details: [docs/RECEIVER-CONTRACT.md](docs/RECEIVER-CONTRACT.md) and [docs/DEDUPLICATION.md](docs/DEDUPLICATION.md).

## Build or buy: what you'd still build either way

| Work | If you build the uploader | With File Connector |
|---|---|---|
| Windows agent: watch a folder, detect completed files, spool them, survive restarts and reboots | You | Provided (compiled) |
| Retries with backoff, outage handling, quarantine for permanent failures, status and diagnostics commands | You | Provided |
| A stable delivery ID per file and a check of every receipt | You | Provided |
| Credential storage on the customer machine (machine-scope DPAPI, restrictive ACLs) | You | Provided |
| HTTPS endpoint, authentication, durable storage, deduplication, receipt | You | **You** (this sample shows how) |
| Making the business operation itself idempotent (an import, a posting, an API call) | You | **You** |
| Installing it as a Windows service at your customers | You | **You** (service identity guidance provided, no installer) |

So File Connector replaces the agent half, not the backend half. Whether that's worth $99 a month depends on how much the agent half would cost you to build, test on real Windows machines and support.

## What is verified

- **Every push:** unit and HTTP tests on Ubuntu and Windows, plus the contract check against the running sample ([ci.yml](.github/workflows/ci.yml)).
- **The real sender:** File Connector's S1 evaluation package (SHA-256 `5eba2333c4e4c92e5f2b17999a763448db13f7ad545f74099e234dd7fe6e7fff`) delivering the files in [test-data/](test-data/) to this sample on a Windows runner, including a receiver outage and recovery, using [scripts/Invoke-S1EndToEnd.ps1](scripts/Invoke-S1EndToEnd.ps1). Result and date: [docs/VERIFICATION.md](docs/VERIFICATION.md).

The sample's storage gives process-crash recovery on one machine. It is not a power-loss or multi-server design; for production, use your database as shown in [docs/DEDUPLICATION.md](docs/DEDUPLICATION.md).

## Repository layout

| Path | What it is |
|---|---|
| `src/ReceiverSample/` | The receiver (no third-party packages) |
| `tests/ReceiverSample.Tests/` | xUnit tests for every rule in the contract |
| `test-data/` | Synthetic files with their SHA-256 and length in `manifest.json` |
| `scripts/Test-ReceiverContract.ps1` | Contract check for any receiver |
| `scripts/Invoke-S1EndToEnd.ps1` | Runs the real File Connector sender against this sample on Windows |
| `docs/` | Walkthrough, contract, deduplication, limits, verification |

## File Connector

- Evaluate free (non-production evaluation terms): https://northboundsoftwaregroup.com/file-connector/evaluate.html?utm_source=github&utm_medium=sample&utm_campaign=fc-acq-1
- Pricing: $99/month or $990/year per licensed software product, unlimited downstream installations during active coverage: https://northboundsoftwaregroup.com/file-connector/?utm_source=github&utm_medium=sample&utm_campaign=fc-acq-1#pricing
- Documentation: https://northboundsoftwaregroup.com/file-connector/docs/

Questions or problems with this sample: open an issue. Questions about File Connector: support@northboundsoftwaregroup.com.

## License

The code and documents in **this repository** are MIT-licensed ([LICENSE](LICENSE)). That license covers this sample only. It grants no rights to File Connector, which is licensed separately under its own evaluation and commercial terms. This sample is not part of File Connector and is not covered by its support policy.
