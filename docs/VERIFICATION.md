# Verification record

## Real File Connector sender against this sample

| | |
|---|---|
| Date | 2026-12-31 (UTC) |
| Sender | File Connector S1 evaluation package, `file-connector-eval-0.1.0-r3h1-p1-s1-win-x64.zip`, SHA-256 `5eba2333c4e4c92e5f2b17999a763448db13f7ad545f74099e234dd7fe6e7fff`, downloaded from the public evaluation page and checked before use |
| Machine | GitHub Actions hosted runner, image `windows-2025-vs2026` 20261213.340.1 (Windows Server 2025, OS 10.0.26100), x64 |
| Runtime | .NET 10 (`Microsoft.NETCore.App` 10.0.x as installed on the runner); sample built with the runner's default SDK |
| Transport | `http://127.0.0.1:5080` with the sender's `--allow-loopback-http` local-testing exception and `--token-env` |
| Script | [`scripts/Invoke-S1EndToEnd.ps1`](../scripts/Invoke-S1EndToEnd.ps1), Windows PowerShell 5.1 |
| Runs | Passed in 3 runs on 2026-12-31; the most recent ran the same code as this commit (only this document is newer) |

Output of each passing run:

```text
PASS receiver sample started
PASS 5 test files delivered with matching receipts; receiver stored each once
PASS receiver outage: new file stays pending in the spool and is retried
PASS after the outage the file is delivered and stored exactly once
All end-to-end checks passed.
```

**What this shows:** the sender accepted this sample's receipts for all five files in `test-data/` (including the empty file), the sample stored each delivery once, and a file created while the sample was stopped stayed in the sender's spool, was retried, and was stored once after the sample came back.

**What it does not show:** HTTPS with a real certificate, the sender running as a Windows service, a reboot, a lost response after commit (the contract check and unit tests cover the receiver's side of that), proxies, domain policy or endpoint protection products. It is one foreground run on a CI machine, not a compatibility statement. File Connector's own Windows verification is described on its [verification page](https://northboundsoftwaregroup.com/file-connector/docs/verification.html).

## Every push

[`ci.yml`](../.github/workflows/ci.yml) builds the sample and runs on Ubuntu and Windows:

- 29 xUnit tests covering every request rule, exact receipts, retries, concurrent retries, reused IDs, account isolation, empty and 10 MiB files;
- `scripts/Test-ReceiverContract.ps1` against the running sample.
