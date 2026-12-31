# Walkthrough: the real sender against this sample

This takes about 15 minutes on one Windows 10 or 11 x64 machine. It runs File Connector's sender against the sample on `127.0.0.1`, with synthetic files, so nothing leaves the machine.

## 1. Get the evaluation package

1. Open the [evaluation page](https://northboundsoftwaregroup.com/file-connector/evaluate.html?utm_source=github&utm_medium=sample&utm_campaign=fc-acq-1), read the evaluation terms, and download the S1 evaluation ZIP.
2. Check its SHA-256 against the value published on that page:

   ```powershell
   (Get-FileHash .\file-connector-eval-0.1.0-r3h1-p1-s1-win-x64.zip -Algorithm SHA256).Hash.ToLower()
   # 5eba2333c4e4c92e5f2b17999a763448db13f7ad545f74099e234dd7fe6e7fff
   ```

3. Extract it to a short local path, for example `C:\FCE\package`. You should see `bin\sender\Agent.dll`.

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) (to build the sample; it also contains the runtime the sender uses).

## 2. Run the scripted end-to-end check

In **Windows PowerShell 5.1**, from this repository:

```powershell
.\scripts\Invoke-S1EndToEnd.ps1 -PackageRoot C:\FCE\package `
    -Dotnet 'C:\Program Files\dotnet\dotnet.exe' -WorkRoot C:\FCS-01
```

It builds and starts the sample with a throwaway token, creates private `source`, `spool` and `logs` folders under `C:\FCS-01` (your account, SYSTEM and Administrators only), and then:

| Step | What it proves |
|---|---|
| Drops the five files from `test-data\`, each followed by an empty `.ready` marker | Completed files are picked up and delivered; every receipt matches; the sample stores each once |
| Stops the receiver and drops one more file | The sender keeps the file in its spool and retries instead of losing it |
| Starts the receiver again | The file is then delivered, and still stored exactly once |

Expected output ends with:

```text
PASS 5 test files delivered with matching receipts; receiver stored each once
PASS receiver outage: new file stays pending in the spool and is retried
PASS after the outage the file is delivered and stored exactly once
All end-to-end checks passed. Evidence: C:\FCS-01\logs
```

Use a new `-WorkRoot` for every run: a spool is bound to its source folder and endpoint.

## 3. Do it by hand (what your customers' machines will do)

Start the sample as in the README's five-minute start, then in Windows PowerShell 5.1:

```powershell
$Package = 'C:\FCE\package'
$Dotnet  = 'C:\Program Files\dotnet\dotnet.exe'
$Root    = 'C:\FCS-02'          # new, short, local; create it private as in the S1 README
$Source  = "$Root\source"; $Spool = "$Root\spool"

& $Dotnet "$Package\bin\sender\Agent.dll" run `
    --source $Source --spool $Spool `
    --endpoint http://127.0.0.1:5080/connector/deliver `
    --token-env FC_TEST_TOKEN --allow-loopback-http
```

Your producer (the software that creates the files) does two things, in this order:

```powershell
$name = 'report-' + [Guid]::NewGuid().ToString('N') + '.csv'
[IO.File]::WriteAllBytes("$Source\$name", $bytes)            # 1. write and close the file
[IO.File]::WriteAllBytes("$Source\$name.ready", [byte[]]@())  # 2. then publish an empty marker
```

Check progress from a second window:

```powershell
& $Dotnet "$Package\bin\sender\Agent.dll" status --spool $Spool
```

`--allow-loopback-http` and `--token-env` are for local testing only. In production the endpoint is HTTPS and the token is stored with the package's `scripts\Protect-Credential.ps1` (machine-scope DPAPI). See the S1 package's `README.md` section 2 and `docs\OPERATIONS.md`.

## 4. Move to your own backend

1. Implement the contract in your stack ([RECEIVER-CONTRACT.md](RECEIVER-CONTRACT.md)). It doesn't need to be .NET.
2. Run `scripts/Test-ReceiverContract.ps1` against your endpoint until it passes.
3. Make the downstream import idempotent ([DEDUPLICATION.md](DEDUPLICATION.md)).
4. Run the sender against your HTTPS endpoint with a test account, then test a duplicate POST, a reused ID, an interrupted response and unavailable storage on your side. A passing local demo alone is not a finished integration.
5. Check your workload against [LIMITATIONS.md](LIMITATIONS.md) before a customer installation.

When it works and you want to ship it to customers, the commercial license is per licensed software product: [pricing](https://northboundsoftwaregroup.com/file-connector/?utm_source=github&utm_medium=sample&utm_campaign=fc-acq-1#pricing).
