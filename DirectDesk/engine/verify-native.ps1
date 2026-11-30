#Requires -Version 7.2
[CmdletBinding()]
param([Parameter(Mandatory)][string]$OutputDirectory)

$ErrorActionPreference = 'Stop'
$core = & (Join-Path $PSScriptRoot 'extract-core.ps1') -OutputDirectory $OutputDirectory
$output = Split-Path -Parent $core.Library
$probe = Join-Path $output 'NativeCoreProbe.exe'
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (Test-Path -LiteralPath $probe) { throw 'Choose a new verification directory.' }
& $compiler /nologo /platform:x64 /target:exe "/out:$probe" (Join-Path $PSScriptRoot 'NativeCoreProbe.cs')
if ($LASTEXITCODE -ne 0) { throw "Native load probe could not be compiled ($LASTEXITCODE)." }
& $probe $core.Library
if ($LASTEXITCODE -ne 0) { throw "Native load probe failed ($LASTEXITCODE)." }
