<#
.SYNOPSIS
    Runs the real File Connector sender (S1 evaluation package) against this receiver sample on one Windows machine.

.DESCRIPTION
    You download the S1 evaluation package yourself from
    https://northboundsoftwaregroup.com/file-connector/evaluate.html and accept its
    evaluation terms there (free 30-day non-production evaluation); this script does not download or redistribute it.

    The script:
      1. builds and starts this receiver sample on http://127.0.0.1:5080 with a throwaway test token and database,
      2. creates fresh private source, spool and work folders (current user, SYSTEM and Administrators only),
      3. drops the files from test-data/ with their .ready markers and runs the sender until all are delivered,
      4. stops the receiver, drops one more file, checks that the sender keeps it pending and retries,
      5. restarts the receiver and checks that the file is then delivered exactly once.

    Loopback HTTP (--allow-loopback-http) is a local-testing exception of the sender.
    Production endpoints must be HTTPS. Synthetic data only.

    Run it in Windows PowerShell 5.1 (the sender's helper scripts target 5.1).

.PARAMETER PackageRoot
    Folder where you extracted the S1 evaluation ZIP (it contains bin\sender\Agent.dll).

.PARAMETER Dotnet
    Absolute path to dotnet.exe (.NET 10 SDK, needed to build the sample).

.PARAMETER WorkRoot
    A NEW short local folder for this run, e.g. C:\FCS-01. It must not exist yet.

.EXAMPLE
    .\scripts\Invoke-S1EndToEnd.ps1 -PackageRoot C:\FCE\package -Dotnet 'C:\Program Files\dotnet\dotnet.exe' -WorkRoot C:\FCS-01
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$PackageRoot,
    [Parameter(Mandatory = $true)][string]$Dotnet,
    [Parameter(Mandatory = $true)][string]$WorkRoot
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 2.0

$repo = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
$agent = Join-Path $PackageRoot 'bin\sender\Agent.dll'
if (-not (Test-Path -LiteralPath $agent)) { throw "Agent.dll not found under $PackageRoot. Extract the S1 evaluation ZIP there." }
if (-not (Test-Path -LiteralPath $Dotnet)) { throw "dotnet.exe not found at $Dotnet" }
if (Test-Path -LiteralPath $WorkRoot) { throw 'CHOOSE_A_NEW_WORK_ROOT' }

function New-PrivateDirectory([string]$Path) {
    $sid = [Security.Principal.WindowsIdentity]::GetCurrent().User
    $acl = New-Object Security.AccessControl.DirectorySecurity
    $acl.SetAccessRuleProtection($true, $false)
    $acl.SetOwner($sid)
    foreach ($sidText in (@($sid.Value, 'S-1-5-18', 'S-1-5-32-544') | Select-Object -Unique)) {
        $entry = New-Object Security.Principal.SecurityIdentifier($sidText)
        $rule = New-Object Security.AccessControl.FileSystemAccessRule(
            $entry, 'FullControl', 'ContainerInherit,ObjectInherit', 'None', 'Allow')
        $acl.AddAccessRule($rule)
    }
    (New-Object IO.DirectoryInfo($Path)).Create($acl)
}

function Get-SenderStatus {
    $text = & $Dotnet $agent status --spool $spool | Out-String
    if ($LASTEXITCODE -ne 0) { throw "status failed: $text" }
    return (ConvertFrom-Json -InputObject $text)
}

function Wait-Status([scriptblock]$Condition, [string]$What, [int]$Seconds = 60) {
    $until = [DateTime]::UtcNow.AddSeconds($Seconds)
    while ([DateTime]::UtcNow -lt $until) {
        if ($script:sender.HasExited) { throw 'SENDER_EXITED_EARLY' }
        if (Test-Path -LiteralPath (Join-Path $spool 'jobs')) {
            $status = Get-SenderStatus
            if ($status.counts.errors -ne 0 -or $status.counts.quarantined -ne 0) {
                throw ('UNEXPECTED_STATUS ' + ($status | ConvertTo-Json -Depth 6 -Compress))
            }
            if (& $Condition $status) { return $status }
        }
        Start-Sleep -Milliseconds 250
    }
    throw "TIMEOUT waiting for: $What"
}

function Start-Receiver([string]$LogName) {
    $p = Start-Process -FilePath $Dotnet -ArgumentList @("`"$receiverDll`"") -PassThru -NoNewWindow `
        -RedirectStandardOutput (Join-Path $logs "$LogName.out.txt") -RedirectStandardError (Join-Path $logs "$LogName.err.txt")
    $until = [DateTime]::UtcNow.AddSeconds(30)
    while ([DateTime]::UtcNow -lt $until) {
        try {
            $r = Invoke-WebRequest -UseBasicParsing -Uri 'http://127.0.0.1:5080/health' -TimeoutSec 2
            if ($r.StatusCode -eq 200) { return $p }
        } catch { Start-Sleep -Milliseconds 250 }
    }
    throw 'RECEIVER_DID_NOT_START'
}

function Add-Completed([string]$From, [string]$Name) {
    $target = Join-Path $source $Name
    [IO.File]::WriteAllBytes($target, [IO.File]::ReadAllBytes($From))   # payload closed first
    [IO.File]::WriteAllBytes($target + '.ready', [byte[]]@())         # then the empty marker
}

function Count-Accepted {
    # Loopback-only stats route, enabled for this run with Receiver__EnableStats.
    $r = Invoke-WebRequest -UseBasicParsing -Uri 'http://127.0.0.1:5080/stats' -TimeoutSec 5
    return [long]((ConvertFrom-Json -InputObject $r.Content).deliveries)
}

$receiver = $null
$sender = $null
try {
    New-PrivateDirectory $WorkRoot
    $source = Join-Path $WorkRoot 'source'; New-PrivateDirectory $source
    $spool = Join-Path $WorkRoot 'spool'; New-PrivateDirectory $spool
    $logs = Join-Path $WorkRoot 'logs'; New-PrivateDirectory $logs
    $build = Join-Path $WorkRoot 'build'

    Write-Host 'Building the receiver sample...'
    & $Dotnet publish (Join-Path $repo 'src\ReceiverSample\ReceiverSample.csproj') -c Release -o $build --nologo -v quiet
    if ($LASTEXITCODE -ne 0) { throw 'BUILD_FAILED' }
    $receiverDll = Join-Path $build 'ReceiverSample.dll'

    # Throwaway test token for this run only: the receiver gets its hash, the sender reads it from an environment variable.
    $bytes = New-Object byte[] 32
    [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($bytes)
    $token = [Convert]::ToBase64String($bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_')
    $sha = [Security.Cryptography.SHA256]::Create()
    $tokenHash = -join ($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($token)) | ForEach-Object { $_.ToString('x2') })
    $env:FC_SAMPLE_E2E_TOKEN = $token
    $env:Receiver__Accounts__0__AccountId = 'e2e-test'
    $env:Receiver__Accounts__0__TokenSha256 = $tokenHash
    $env:Receiver__StoreDirectory = Join-Path $WorkRoot 'receiver-store'
    $env:Receiver__EnableStats = 'true'
    $env:Urls = 'http://127.0.0.1:5080'

    $receiver = Start-Receiver 'receiver-1'
    Write-Host 'PASS receiver sample started'

    $files = @(Get-ChildItem -LiteralPath (Join-Path $repo 'test-data') -File | Where-Object { $_.Name -ne 'manifest.json' })
    foreach ($f in $files) { Add-Completed $f.FullName $f.Name }

    $senderArgs = @("`"$agent`"", 'run', '--source', "`"$source`"", '--spool', "`"$spool`"",
        '--endpoint', 'http://127.0.0.1:5080/connector/deliver', '--token-env', 'FC_SAMPLE_E2E_TOKEN',
        '--allow-loopback-http', '--poll-ms', '200', '--retry-ms', '300', '--max-retry-ms', '1000', '--timeout-ms', '5000')
    $sender = Start-Process -FilePath $Dotnet -ArgumentList $senderArgs -PassThru -NoNewWindow `
        -RedirectStandardOutput (Join-Path $logs 'sender.out.txt') -RedirectStandardError (Join-Path $logs 'sender.err.txt')

    $count = $files.Count
    $s = Wait-Status { param($st) $st.counts.delivered -eq $count -and $st.counts.total -eq $count } "$count delivered"
    if ((Count-Accepted) -ne $count) { throw "RECEIVER_ACCEPTED_COUNT $(Count-Accepted) (expected $count)" }
    Write-Host "PASS $count test files delivered with matching receipts; receiver stored each once"

    # Outage: the receiver goes away, a new file arrives, the sender must keep it and retry.
    Stop-Process -Id $receiver.Id -Force; $receiver.WaitForExit(); $receiver = $null
    $outageName = 'outage-' + [Guid]::NewGuid().ToString('N').Substring(0, 12) + '.csv'
    Add-Completed (Join-Path $repo 'test-data\report-0001.csv') $outageName
    $total = $count + 1
    $s = Wait-Status { param($st) $st.counts.pending -eq 1 -and $st.counts.total -eq $total -and
        @($st.jobs | Where-Object { $_.attempts -ge 1 -and $_.lastError }).Count -ge 1 } 'pending retry during outage'
    Write-Host 'PASS receiver outage: new file stays pending in the spool and is retried'

    $receiver = Start-Receiver 'receiver-2'
    $s = Wait-Status { param($st) $st.counts.delivered -eq $total -and $st.counts.total -eq $total } 'delivery after the receiver returns'
    if ((Count-Accepted) -ne $total) { throw "RECEIVER_ACCEPTED_COUNT $(Count-Accepted) (expected $total)" }
    Write-Host 'PASS after the outage the file is delivered and stored exactly once'

    $s | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $logs 'final-status.json') -Encoding UTF8
    Write-Host "All end-to-end checks passed. Evidence: $logs"
}
finally {
    if ($sender -and -not $sender.HasExited) { Stop-Process -Id $sender.Id -Force }
    if ($receiver -and -not $receiver.HasExited) { Stop-Process -Id $receiver.Id -Force }
    foreach ($v in 'FC_SAMPLE_E2E_TOKEN', 'Receiver__Accounts__0__TokenSha256', 'Receiver__EnableStats') { Remove-Item "Env:$v" -ErrorAction SilentlyContinue }
}
