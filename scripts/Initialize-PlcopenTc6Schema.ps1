# Downloads the unchanged official schema for local build/test use. The schema
# and binaries embedding it must not be redistributed without applicable rights.
[CmdletBinding()]
param(
    [string]$RepositoryRoot = (Split-Path -Parent $PSScriptRoot)
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$archiveUri = 'https://www.plcopen.org/download_file/force/d397ab98-6a21-47d5-9fb1-37da9e94ef34/342/'
$archiveLength = 7431L
$archiveSha256 = '2e412f478a21fdedaf758cb7da19e333bcbf95e30b56ee24293f09dc32244b99'
$schemaName = 'tc6_xml_v201.xsd'
$schemaLength = 85975L
$schemaSha256 = '591b92ba65018a77c32ab9e606abf27bd810cb1f7761d972a85689531c51e20f'
$schemaDirectory = Join-Path ([System.IO.Path]::GetFullPath($RepositoryRoot)) 'src/PlcMcp.Engineering/Plcopen/Schemas'
$schemaPath = Join-Path $schemaDirectory $schemaName
$provenancePath = Join-Path $schemaDirectory 'provenance.json'

function Assert-FileIntegrity([string]$Path, [long]$Length, [string]$Sha256) {
    $item = Get-Item -LiteralPath $Path -Force
    if ($item.PSIsContainer -or ($item.Attributes -band [System.IO.FileAttributes]::ReparsePoint)) {
        throw "Expected a regular file: $Path"
    }
    if ($item.Length -ne $Length -or (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash -ine $Sha256) {
        throw "Integrity mismatch; refusing to overwrite or use: $Path"
    }
}

$provenance = Get-Content -LiteralPath $provenancePath -Raw -Encoding UTF8 | ConvertFrom-Json
if ($provenance.archiveUrl -cne $archiveUri -or $provenance.archiveBytes -ne $archiveLength -or
    $provenance.archiveSha256 -cne $archiveSha256 -or $provenance.archiveEntry -cne $schemaName -or
    $provenance.schemaBytes -ne $schemaLength -or $provenance.schemaSha256 -cne $schemaSha256) {
    throw 'PLCopen provenance differs from the pinned official source. Review the source before updating the initializer.'
}

if (Test-Path -LiteralPath $schemaPath) {
    Assert-FileIntegrity $schemaPath $schemaLength $schemaSha256
    Write-Output "PLCopen TC6 schema already initialized and verified ($schemaSha256)."
    return
}

Add-Type -AssemblyName System.Net.Http
Add-Type -AssemblyName System.IO.Compression
# Windows PowerShell 5.1 can otherwise negotiate an obsolete TLS version.
[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
$workDirectory = Join-Path ([System.IO.Path]::GetTempPath()) ('plcmcp-tc6-' + [Guid]::NewGuid().ToString('N'))
$archivePath = Join-Path $workDirectory 'official.zip'
$extractedPath = Join-Path $schemaDirectory ('.tc6-initialize-' + [Guid]::NewGuid().ToString('N') + '.tmp')
$null = New-Item -ItemType Directory -Path $workDirectory
$httpHandler = $null
$httpClient = $null
$timeoutCancellation = $null
try {
    $httpHandler = New-Object System.Net.Http.HttpClientHandler
    $httpHandler.AllowAutoRedirect = $false
    $httpClient = New-Object System.Net.Http.HttpClient($httpHandler)
    $httpClient.Timeout = [TimeSpan]::FromSeconds(60)
    $timeoutCancellation = New-Object System.Threading.CancellationTokenSource
    $timeoutCancellation.CancelAfter(60000)
    $uri = [Uri]$archiveUri
    for ($redirectCount = 0; $redirectCount -le 5; $redirectCount++) {
        if ($uri.Scheme -cne 'https' -or $uri.DnsSafeHost -notin @('www.plcopen.org', 'plcopen.org')) {
            throw 'The official schema download redirected outside the allowed HTTPS publisher.'
        }
        $response = $httpClient.GetAsync($uri, [Net.Http.HttpCompletionOption]::ResponseHeadersRead, $timeoutCancellation.Token).GetAwaiter().GetResult()
        try {
            $status = [int]$response.StatusCode
            if ($status -in @(301, 302, 303, 307, 308)) {
                if ($redirectCount -eq 5 -or $null -eq $response.Headers.Location) {
                    throw 'The official schema download exceeded the redirect limit or omitted its location.'
                }
                $uri = New-Object Uri($uri, $response.Headers.Location)
                continue
            }
            $null = $response.EnsureSuccessStatusCode()
            if ($null -ne $response.Content.Headers.ContentLength -and $response.Content.Headers.ContentLength -ne $archiveLength) {
                throw 'The official archive Content-Length differs from the pinned source.'
            }
            $downloadStream = $response.Content.ReadAsStreamAsync().GetAwaiter().GetResult()
            $archiveStream = [IO.File]::Open($archivePath, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write)
            try {
                $buffer = New-Object byte[] 4096
                $received = 0L
                while (($count = $downloadStream.ReadAsync($buffer, 0, $buffer.Length, $timeoutCancellation.Token).GetAwaiter().GetResult()) -gt 0) {
                    $received += $count
                    if ($received -gt $archiveLength) { throw 'The official archive exceeded its pinned byte limit.' }
                    $archiveStream.Write($buffer, 0, $count)
                }
            }
            finally {
                $archiveStream.Dispose()
                $downloadStream.Dispose()
            }
            break
        }
        finally { $response.Dispose() }
    }
    Assert-FileIntegrity $archivePath $archiveLength $archiveSha256
    $zipStream = [IO.File]::OpenRead($archivePath)
    $zip = New-Object IO.Compression.ZipArchive($zipStream, [IO.Compression.ZipArchiveMode]::Read)
    try {
        if ($zip.Entries.Count -ne 1 -or $zip.Entries[0].FullName -cne $schemaName -or $zip.Entries[0].Length -ne $schemaLength) {
            throw 'The official archive must contain only the exact pinned XSD entry.'
        }
        $entryStream = $zip.Entries[0].Open()
        $schemaStream = [IO.File]::Open($extractedPath, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write)
        try {
            $buffer = New-Object byte[] 4096
            $extracted = 0L
            while (($count = $entryStream.Read($buffer, 0, $buffer.Length)) -gt 0) {
                $extracted += $count
                if ($extracted -gt $schemaLength) { throw 'The XSD exceeded its pinned byte limit.' }
                $schemaStream.Write($buffer, 0, $count)
            }
        }
        finally {
            $schemaStream.Dispose()
            $entryStream.Dispose()
        }
    }
    finally {
        $zip.Dispose()
        $zipStream.Dispose()
    }
    Assert-FileIntegrity $extractedPath $schemaLength $schemaSha256
    # Staging in the destination directory makes this a same-volume move.
    # File.Move has no overwrite option: a concurrent initializer cannot replace
    # an existing file, including one with an unexpected hash.
    try { [IO.File]::Move($extractedPath, $schemaPath) }
    catch [IO.IOException] {
        if (-not (Test-Path -LiteralPath $schemaPath)) { throw }
        Assert-FileIntegrity $schemaPath $schemaLength $schemaSha256
    }
    Assert-FileIntegrity $schemaPath $schemaLength $schemaSha256
    Write-Output "PLCopen TC6 schema downloaded unchanged and verified ($schemaSha256)."
}
finally {
    if ($null -ne $httpClient) { $httpClient.Dispose() }
    if ($null -ne $httpHandler) { $httpHandler.Dispose() }
    if ($null -ne $timeoutCancellation) { $timeoutCancellation.Dispose() }
    # Only remove this invocation's known files. No recursive directory delete.
    foreach ($temporaryFile in @($archivePath, $extractedPath)) {
        if (Test-Path -LiteralPath $temporaryFile) { Remove-Item -LiteralPath $temporaryFile -Force }
    }
    if (Test-Path -LiteralPath $workDirectory) { Remove-Item -LiteralPath $workDirectory }
}
