#requires -Version 7.0
<#
.SYNOPSIS
Creates a new, independent local deployment of a trusted Desktop publish.
Treat each deployment as immutable. Update by creating a new sibling directory.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PublishedDirectory,
    [Parameter(Mandatory)][ValidatePattern('^[a-zA-Z0-9_-][a-zA-Z0-9_.-]*$')][string]$DestinationName
)

$ErrorActionPreference = 'Stop'
$source = Get-Item -LiteralPath $PublishedDirectory
if (!$source.PSIsContainer -or !$source.Parent -or $DestinationName.EndsWith('.')) {
    throw 'Expected a publish directory and a new sibling directory name.'
}
foreach ($exe in 'AiOrchestration.Desktop.exe', 'Host/AiOrchestration.Host.exe') {
    if (!(Test-Path -LiteralPath (Join-Path $source.FullName $exe) -PathType Leaf)) {
        throw "Missing published executable $exe"
    }
}
$destination = Join-Path $source.Parent.FullName $DestinationName
if (Test-Path -LiteralPath $destination) {
    throw "Destination already exists: $destination"
}

# Never link back into the publish tree. A later publish must not change this copy.
$null = New-Item -ItemType Directory -Path $destination
Get-ChildItem -LiteralPath $source.FullName -Force |
    Where-Object { $_.Name -ne 'Host' } |
    Copy-Item -Destination $destination -Recurse
$hostDirectory = Join-Path $destination Host
$null = New-Item -ItemType Directory -Path $hostDirectory
$shared = 0
$saved = 0L
foreach ($file in Get-ChildItem -LiteralPath (Join-Path $source.FullName Host) -Force) {
    $local = Join-Path $destination $file.Name
    $target = Join-Path $hostDirectory $file.Name
    if (!$file.PSIsContainer -and $file.Extension -eq '.dll' -and
        [IO.File]::Exists($local) -and $file.Length -eq (Get-Item -LiteralPath $local).Length -and
        (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash -eq
        (Get-FileHash -LiteralPath $local -Algorithm SHA256).Hash) {
        try {
            $null = New-Item -ItemType HardLink -Path $target -Target $local
            $shared++
            $saved += $file.Length
            continue
        }
        catch {
            if (Test-Path -LiteralPath $target) { throw }
            Write-Verbose "Hard links unavailable, copying $($file.Name)."
        }
    }
    Copy-Item -LiteralPath $file.FullName -Destination $hostDirectory -Recurse
}
[pscustomobject]@{ Directory = $destination; SharedDlls = $shared; BytesSaved = $saved }
