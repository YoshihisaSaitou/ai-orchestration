#requires -Version 7.0
# Build the optional x64 entry point for a standalone Debug publish.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$PublishedDirectory)

$ErrorActionPreference = 'Stop'
$destination = (Get-Item -LiteralPath $PublishedDirectory).FullName
foreach ($name in 'AiOrchestration.Desktop.exe','Host/AiOrchestration.Host.exe') {
    if (!(Test-Path -LiteralPath (Join-Path $destination $name) -PathType Leaf)) {
        throw "Missing published executable $name"
    }
}
$vswhere = Join-Path ([Environment]::GetFolderPath('ProgramFilesX86')) 'Microsoft Visual Studio/Installer/vswhere.exe'
$vs = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (!$vs) { throw 'MSVC x64 build tools required.' }
$version = (Get-Content (Join-Path $vs 'VC/Auxiliary/Build/Microsoft.VCToolsVersion.default.txt') -Raw).Trim()
$vc = Join-Path $vs "VC/Tools/MSVC/$version"
$kit = (Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows Kits\Installed Roots').KitsRoot10
$sdk = Get-ChildItem (Join-Path $kit Lib) -Directory |
    Where-Object { $_.Name -match '^10\.0\.\d+\.\d+$' -and (Test-Path (Join-Path $_.FullName 'um/x64/kernel32.lib')) } |
    Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1 -ExpandProperty Name
if (!$sdk) { throw 'Windows SDK x64 required.' }

$include = Join-Path $kit "Include/$sdk"
$lib = Join-Path $kit "Lib/$sdk"
$output = Join-Path $PSScriptRoot 'artifacts/launcher-x64'
$null = New-Item -ItemType Directory -Force -Path $output
Push-Location (Join-Path $PSScriptRoot 'src/Launcher')
try {
    & (Join-Path $kit "bin/$sdk/x64/rc.exe") /nologo /fo "$output/Start.res" Start.rc
    if ($LASTEXITCODE) { throw 'Resource compilation failed' }
    & (Join-Path $vc 'bin/Hostx64/x64/cl.exe') @(
        '/nologo', '/O2', '/MT', '/EHsc', '/std:c++17', '/W4', '/utf-8',
        "/I$vc/include", "/I$include/ucrt", "/I$include/shared", "/I$include/um",
        "/Fo$output/Start.obj", "/Fe$output/AiOrchestration.Start.exe", 'Start.cpp', "$output/Start.res",
        '/link', '/SUBSYSTEM:WINDOWS', "/LIBPATH:$vc/lib/x64", "/LIBPATH:$lib/um/x64",
        "/LIBPATH:$lib/ucrt/x64", 'kernel32.lib', 'ole32.lib', 'user32.lib'
    )
    if ($LASTEXITCODE) { throw 'Native launcher compilation failed' }
    Copy-Item -LiteralPath "$output/AiOrchestration.Start.exe" -Destination $destination
}
finally { Pop-Location }
