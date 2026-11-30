param(
    [Parameter(Mandatory=$true)][string]$ReleaseDirectory,
    [Parameter(Mandatory=$true)][string]$WixBin,
    [Parameter(Mandatory=$true)][string]$OutputDirectory
)
$ErrorActionPreference = 'Stop'
$release = (Resolve-Path -LiteralPath $ReleaseDirectory).Path
$toolbox = (Resolve-Path -LiteralPath $WixBin).Path
$output = [IO.Directory]::CreateDirectory([IO.Path]::GetFullPath($OutputDirectory)).FullName
$app = [Reflection.AssemblyName]::GetAssemblyName((Join-Path $release 'DirectDesk.exe'))
$version = $app.Version
if ($app.Name -ne 'DirectDesk' -or $version.Revision -ne 0 -or
    $version.Major -gt 255 -or $version.Minor -gt 255 -or $version.Build -gt 65535) {
    throw 'A versioned DirectDesk release is required.'
}
$rust = @(Get-ChildItem -LiteralPath (Join-Path $release 'RustDesk') -File | Where-Object { $_.Name -eq 'DirectDeskEngine.exe' -or $_.Name -like 'rustdesk-*-x86_64.exe' })
if ($rust.Count -ne 1) { throw 'Expected one bundled RustDesk client.' }
if ($app.Version -ge [version]'1.11.9.0' -and $rust[0].Name -cne 'DirectDeskEngine.exe') { throw 'The native release requires its own engine.' }
$versionText = $version.ToString(3)
# Rebuilding the same app release keeps its Windows Installer product identity.
$productCode = '78DD1015-7803-4A28-9A1B-BC21{0:X2}{1:X2}{2:X4}' -f $version.Major,$version.Minor,$version.Build
$icon = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\DirectDesk.ico')).Path
$build = [IO.Directory]::CreateDirectory((Join-Path ([IO.Path]::GetTempPath()) ('DirectDesk-msi-' + [guid]::NewGuid().ToString('N')))).FullName
$object = Join-Path $build 'DirectDesk.wixobj'
$name = "DirectDesk-$versionText-Setup-x64.msi"
$target = Join-Path $output $name
if (Test-Path -LiteralPath $target) { throw "Installer already exists: $target" }

& (Join-Path $toolbox 'candle.exe') -nologo -arch x64 "-dReleaseDir=$release" "-dAppVersion=$versionText" `
    "-dProductCode=$productCode" "-dProductIcon=$icon" "-dRustExeName=$($rust[0].Name)" `
    -out $object (Join-Path $PSScriptRoot 'DirectDesk.wxs')
if ($LASTEXITCODE) { throw "WiX compilation failed ($LASTEXITCODE)." }
& (Join-Path $toolbox 'light.exe') -nologo -spdb -ext WixUIExtension -ext WixNetFxExtension -cultures:zh-CN `
    -out (Join-Path $build $name) $object
if ($LASTEXITCODE) { throw "WiX packaging or validation failed ($LASTEXITCODE)." }
[IO.File]::Move((Join-Path $build $name), $target)
Get-Item -LiteralPath $target
