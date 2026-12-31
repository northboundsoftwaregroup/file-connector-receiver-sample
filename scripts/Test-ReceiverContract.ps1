<#
.SYNOPSIS
    Checks any HTTPS receiver (any language) against the File Connector receiver contract.

.DESCRIPTION
    Sends synthetic deliveries exactly as File Connector does (raw bytes, identity
    headers) and checks the answers: exact receipt on first delivery, the same
    receipt on a retry, 409 on a reused ID, and rejection of bad credentials and
    bad hashes. Use a TEST account and synthetic data only.

    It does not replace testing with the File Connector sender itself, and it
    cannot check unavailable storage or a crash after commit; see docs/WALKTHROUGH.md.

.PARAMETER Endpoint
    Full URL of your ingestion route, e.g. https://vendor.example/connector/deliver.

.PARAMETER TokenVariable
    Name of the environment variable that holds your test bearer token. The token
    is never taken on the command line.

.EXAMPLE
    $env:FC_TEST_TOKEN = Read-Host 'Test token' -MaskInput
    ./scripts/Test-ReceiverContract.ps1 -Endpoint http://127.0.0.1:5080/connector/deliver
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [Uri] $Endpoint,
    [string] $TokenVariable = 'FC_TEST_TOKEN'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if ($PSVersionTable.PSVersion.Major -lt 7) { throw 'Requires PowerShell 7 or later.' }
$token = [Environment]::GetEnvironmentVariable($TokenVariable)
if ([string]::IsNullOrEmpty($token)) { throw "Set the test token in `$env:$TokenVariable first." }

$client = [System.Net.Http.HttpClient]::new()
$client.Timeout = [TimeSpan]::FromSeconds(10)   # File Connector's default request timeout
$failures = 0

function Send-Delivery([byte[]] $Body, [string] $Id, [string] $Name, [string] $Sha = $null, [string] $Bearer = $token) {
    if (-not $Sha) { $Sha = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($Body)).ToLowerInvariant() }
    $request = [System.Net.Http.HttpRequestMessage]::new([System.Net.Http.HttpMethod]::Post, $Endpoint)
    $request.Content = [System.Net.Http.ByteArrayContent]::new($Body)
    $request.Content.Headers.ContentType = 'application/octet-stream'
    $request.Headers.Authorization = [System.Net.Http.Headers.AuthenticationHeaderValue]::new('Bearer', $Bearer)
    [void] $request.Headers.TryAddWithoutValidation('X-Delivery-Id', $Id)
    [void] $request.Headers.TryAddWithoutValidation('X-Content-SHA256', $Sha)
    [void] $request.Headers.TryAddWithoutValidation('X-File-Name', $Name)
    $response = $client.SendAsync($request).GetAwaiter().GetResult()
    $mediaType = if ($response.Content.Headers.ContentType) { $response.Content.Headers.ContentType.MediaType } else { $null }
    [pscustomobject]@{
        Status      = [int] $response.StatusCode
        ContentType = $mediaType
        Body        = $response.Content.ReadAsStringAsync().GetAwaiter().GetResult()
    }
}

function Check([string] $Name, [bool] $Passed, [string] $Detail = '') {
    if ($Passed) { Write-Host "PASS  $Name" }
    else { Write-Host "FAIL  $Name $Detail"; $script:failures++ }
}

function Test-Receipt($Response, [string] $Id, [string] $Sha, [long] $Length, [string] $Name) {
    if ($Response.Status -ne 200 -or $Response.ContentType -ne 'application/json') { return $false }
    if ([Text.Encoding]::UTF8.GetByteCount($Response.Body) -gt 4096) { return $false }
    $r = $Response.Body | ConvertFrom-Json
    return ($r.deliveryId -ceq $Id -and $r.sha256 -ceq $Sha -and [long] $r.length -eq $Length -and $r.sourceName -ceq $Name)
}

# The exact 13-byte example from the receiver documentation: "sku,qty\nA1,2\n".
$example = [Text.Encoding]::ASCII.GetBytes("sku,qty`nA1,2`n")
$exampleSha = 'fa5959e17d78f3173ad130e50fe87904375c519b4a506c1d3057d67d21b9ae16'
$name = 'contract-check-' + [Guid]::NewGuid().ToString('N').Substring(0, 12) + '.csv'
$id = [Guid]::NewGuid().ToString('D')

$first = Send-Delivery $example $id $name
Check 'first delivery returns 200 and the exact receipt' (Test-Receipt $first $id $exampleSha 13 $name) "($($first.Status) $($first.Body))"

$retry = Send-Delivery $example $id $name
Check 'retry with the same ID returns the same receipt' (Test-Receipt $retry $id $exampleSha 13 $name) "($($retry.Status) $($retry.Body))"

$conflict = Send-Delivery ([Text.Encoding]::ASCII.GetBytes("sku,qty`nA1,9`n")) $id $name
Check 'same ID with different bytes returns 409' ($conflict.Status -eq 409) "(got $($conflict.Status))"

$renamed = Send-Delivery $example $id ('other-' + $name)
Check 'same ID with a different name returns 409' ($renamed.Status -eq 409) "(got $($renamed.Status))"

$badToken = Send-Delivery $example ([Guid]::NewGuid().ToString('D')) $name -Bearer 'not-the-test-token'
Check 'wrong token is refused with 401 or 403' ($badToken.Status -in 401, 403) "(got $($badToken.Status))"

$badHash = Send-Delivery $example ([Guid]::NewGuid().ToString('D')) $name -Sha ('0' * 64)
Check 'hash that does not match the bytes is refused with 4xx' ($badHash.Status -ge 400 -and $badHash.Status -lt 500) "(got $($badHash.Status))"

$empty = Send-Delivery ([byte[]]@()) ([Guid]::NewGuid().ToString('D')) ('empty-' + $name)
Check 'empty file is accepted' ($empty.Status -eq 200) "(got $($empty.Status))"

$client.Dispose()
if ($failures -gt 0) { Write-Host "$failures check(s) failed."; exit 1 }
Write-Host 'All contract checks passed.'
