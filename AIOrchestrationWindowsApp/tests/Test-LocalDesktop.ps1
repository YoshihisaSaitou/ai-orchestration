#requires -Version 7.0
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$scriptPath = Join-Path $root New-LocalDesktop.ps1
$work = Join-Path $root "artifacts/layout-$([guid]::NewGuid())"
$source = Join-Path $work Publish
$null = New-Item -ItemType Directory -Path (Join-Path $source Host/nested) -Force
foreach ($file in 'AiOrchestration.Desktop.exe', 'Host/AiOrchestration.Host.exe',
                  'common.dll', 'Host/common.dll', 'different.dll', 'Host/nested/item.dat') {
    Set-Content -LiteralPath (Join-Path $source $file) -Value 'original' -NoNewline
}
Set-Content -LiteralPath (Join-Path $source Host/different.dll) -Value 'distinct' -NoNewline

$result = & $scriptPath -PublishedDirectory $source -DestinationName Local
if ($result.SharedDlls -gt 1 -or $result.BytesSaved -ne 8 * $result.SharedDlls) {
    throw 'Unexpected file sharing'
}
Set-Content -LiteralPath (Join-Path $source common.dll) -Value 'modified' -NoNewline
foreach ($file in 'common.dll', 'Host/common.dll', 'different.dll', 'Host/nested/item.dat') {
    if ((Get-Content -LiteralPath (Join-Path $result.Directory $file) -Raw) -ne 'original') {
        throw "Missing or coupled file $file"
    }
}
if ((Get-Content -LiteralPath (Join-Path $result.Directory Host/different.dll) -Raw) -ne 'distinct') {
    throw 'Different bytes with identical length must stay separate'
}
try {
    & $scriptPath -PublishedDirectory $source -DestinationName Local
    throw 'Existing destination was accepted'
}
catch {
    if ($_.Exception.Message -notlike 'Destination already exists*') { throw }
}
Write-Output "PASS local copy, isolation, same-length mismatch and overwrite refusal. Shared DLLs: $($result.SharedDlls)"
