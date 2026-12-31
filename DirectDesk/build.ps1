param([switch]$Verify, [switch]$BuildChecks, [string]$NativeEngine, [string]$PublicUpdateUrl)
$ErrorActionPreference = 'Stop'
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$compiler = Join-Path $framework 'csc.exe'
$outDir = Join-Path $PSScriptRoot 'bin'
[void][IO.Directory]::CreateDirectory($outDir)
$rustFolder = Join-Path $PSScriptRoot 'vendor\RustDesk'
$qrFile = Join-Path $PSScriptRoot 'vendor\QRCoder\QRCoder.dll'
$crypto = Join-Path $PSScriptRoot 'vendor\BouncyCastle\BouncyCastle.Cryptography.dll'
if ((Get-FileHash -LiteralPath $crypto -Algorithm SHA256).Hash -ne '4F96977E9C67334742C683410B3A361258219F0D3084A5E0BC10FBA96CF23A0D') {
    throw 'Bouncy Castle does not match the pinned NuGet 2.7.0 .NET Framework binary.'
}
Copy-Item -LiteralPath $crypto -Destination $outDir -Force
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'vendor\BouncyCastle\LICENSE.md') -Destination (Join-Path $outDir 'BouncyCastle-LICENSE.md') -Force
if ((Get-FileHash -LiteralPath $qrFile -Algorithm SHA256).Hash -ne '1DBFCDB018586C50527D939831931798BBAD93BAA61058FB77E5F4B6E2E5C6A8') {
    throw 'QRCoder does not match the pinned upstream .NET Framework binary.'
}
$rustFile = Join-Path $rustFolder 'rustdesk-1.5.3-x86_64.exe'
$rustOut = Join-Path $outDir 'RustDesk'
[void][IO.Directory]::CreateDirectory($rustOut)
Copy-Item -LiteralPath (Join-Path $rustFolder 'LICENSE.txt') -Destination $rustOut -Force
if (!$NativeEngine) {
    if ((Get-FileHash -LiteralPath $rustFile -Algorithm SHA256).Hash -ne '523BA0EFBF62A21739961B62C7DAAFFB44D3DA86139C546B364FD4E1333ED249') {
        throw 'The RustDesk portable executable does not match the pinned upstream release.'
    }
    Copy-Item -LiteralPath $rustFile -Destination $rustOut -Force
}
$manifest=Join-Path $PSScriptRoot 'app.manifest'
$nativeResources=@()
$updateResources=@()
if ($PublicUpdateUrl) {
    if (!$NativeEngine) { throw 'A public update build requires the native engine.' }
    $uri=$null
    if (![uri]::TryCreate($PublicUpdateUrl,[UriKind]::Absolute,[ref]$uri) -or $uri.Scheme -cne 'https' -or
        $uri.UserInfo -or $uri.Query -or $uri.Fragment -or $PublicUpdateUrl.Length -gt 512) {
        throw 'The public update address must be an HTTPS directory URL.'
    }
    $endpoint=Join-Path $outDir 'PublicUpdate.txt'
    [IO.File]::WriteAllText($endpoint,($uri.AbsoluteUri.TrimEnd('/')+'/'),[Text.UTF8Encoding]::new($false))
    $updateResources=@('/resource:'+$endpoint+',DirectDesk.UpdateEndpoint')
} else {
    $privateConfig=Join-Path $PSScriptRoot '.private-company-update.txt'
    if (Test-Path -LiteralPath $privateConfig) { $updateResources=@('/resource:'+$privateConfig+',DirectDesk.CompanyUpdateConfig') }
}
if($NativeEngine) {
    $engine=(Resolve-Path -LiteralPath $NativeEngine).Path
    if ([IO.Path]::GetFileName($engine) -cne 'DirectDeskEngine.exe') { throw 'Expected the native Windows engine.' }
    $installed=Join-Path $rustOut 'DirectDeskEngine.exe'
    if($engine -ne $installed) { Copy-Item -LiteralPath $engine -Destination $installed -Force }
    $digest=Join-Path $outDir 'NativeEngine.sha256'
    [IO.File]::WriteAllText($digest,(Get-FileHash -LiteralPath $installed).Hash,[Text.Encoding]::ASCII)
    $nativeManifest=Join-Path $outDir 'native-app.manifest'
    $content=[IO.File]::ReadAllText($manifest).Replace('version="1.11.8.0"','version="1.12.8.0"')
    [IO.File]::WriteAllText($nativeManifest,$content,[Text.UTF8Encoding]::new($false))
    $manifest=$nativeManifest
    $nativeResources=@('/define:DIRECTDESK_NATIVE_ENGINE',('/resource:'+$digest+',DirectDesk.NativeEngineDigest'))
}
$refs = @('System.dll','System.Core.dll','System.Drawing.dll','System.Windows.Forms.dll','System.Security.dll','System.Xaml.dll',
    'System.IO.Compression.dll','System.Web.Extensions.dll','WPF\WindowsBase.dll','WPF\PresentationCore.dll','WPF\PresentationFramework.dll') |
    ForEach-Object { '/reference:' + (Join-Path $framework $_) }
$sources = @(Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'src') -Filter '*.cs' | Sort-Object Name | ForEach-Object FullName)
$common = @('/nologo','/platform:x64','/optimize+','/unsafe+','/codepage:65001','/warn:4',
    ('/reference:' + $crypto),
    ('/win32icon:' + (Join-Path $PSScriptRoot 'DirectDesk.ico')),
    ('/win32manifest:' + $manifest),
    ('/reference:' + (Join-Path $PSScriptRoot 'vendor\QRCoder\QRCoder.dll')),
    ('/resource:' + (Join-Path $PSScriptRoot 'vendor\QRCoder\QRCoder.dll') + ',DirectDesk.QRCoder.dll'),
    ('/resource:' + (Join-Path $PSScriptRoot 'src\Main.xaml') + ',DirectDesk.Main.xaml'),
    ('/resource:' + (Join-Path $PSScriptRoot 'src\Theme.xaml') + ',DirectDesk.Theme.xaml'),
    ('/resource:' + (Join-Path $PSScriptRoot 'src\TransferCard.xaml') + ',DirectDesk.TransferCard.xaml'),
    ('/resource:' + (Join-Path $PSScriptRoot 'src\UpdatePublisher.xml') + ',DirectDesk.UpdatePublisher')) + $nativeResources + $updateResources + $refs
$app = Join-Path $outDir 'DirectDesk.exe'
& $compiler @common '/target:winexe' '/main:DirectDesk.Program' ("/out:" + $app) @sources
if ($LASTEXITCODE -ne 0) { throw 'Application build failed.' }
Write-Output $app
if ($Verify -or $BuildChecks) {
    $checks = Join-Path $outDir 'DirectDesk.Checks.exe'
    $testSources = @(Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'checks') -Filter '*.cs' | Sort-Object Name | ForEach-Object FullName)
    & $compiler @common '/target:exe' '/main:DirectDesk.Checks' ("/out:" + $checks) @sources @testSources
    if ($LASTEXITCODE -ne 0) { throw 'Checks build failed.' }
    if ($Verify) {
        & $checks
        if ($LASTEXITCODE -ne 0) { throw 'Verification failed.' }
    }
}
