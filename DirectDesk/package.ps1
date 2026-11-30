param([string]$OutputDirectory=(Join-Path $PSScriptRoot '..\outputs'))
$ErrorActionPreference='Stop'
$project=$PSScriptRoot
$application=Join-Path $project 'bin\DirectDesk.exe'
$identity=[Reflection.AssemblyName]::GetAssemblyName($application)
if($identity.Name -ne 'DirectDesk' -or $identity.Version.Revision -ne 0){throw 'Build DirectDesk before packaging.'}
$releaseVersion=$identity.Version.ToString(3)
$output=[IO.Directory]::CreateDirectory([IO.Path]::GetFullPath($OutputDirectory)).FullName
$release=Join-Path $output ('DirectDesk-'+$releaseVersion)
$payload=[ordered]@{'DirectDesk.exe'='bin\DirectDesk.exe';'BouncyCastle.Cryptography.dll'='bin\BouncyCastle.Cryptography.dll';'许可证\BouncyCastle.md'='vendor\BouncyCastle\LICENSE.md';'使用说明.md'='README.md';'RustDesk\rustdesk-1.5.3-x86_64.exe'='vendor\RustDesk\rustdesk-1.5.3-x86_64.exe';'RustDesk\LICENSE.txt'='vendor\RustDesk\LICENSE.txt';'许可证\QRCoder-MIT.txt'='vendor\QRCoder\LICENSE.txt'}
$nativeDigest=[Reflection.Assembly]::LoadFrom($application).GetManifestResourceStream('DirectDesk.NativeEngineDigest')
if($nativeDigest) {
    $payload.Remove('RustDesk\rustdesk-1.5.3-x86_64.exe')
    $payload.Add('RustDesk\DirectDeskEngine.exe','bin\RustDesk\DirectDeskEngine.exe')
    $enginePath=Join-Path $project $payload['RustDesk\DirectDeskEngine.exe']
    $reader=[IO.StreamReader]::new($nativeDigest)
    try {$expected=$reader.ReadToEnd().Trim()} finally {$reader.Dispose()}
    if($expected -cne (Get-FileHash -LiteralPath $enginePath).Hash){throw 'Packaged native engine differs from the application digest.'}
} elseif($identity.Version -ge [version]'1.11.9.0'){throw 'The native release requires an embedded engine digest.'}
if((Get-Item -LiteralPath (Join-Path $project 'bin\DirectDesk.exe')).VersionInfo.FileVersion -ne ($releaseVersion+'.0')){throw 'Unexpected executable version'}
foreach($relative in $payload.Keys) {
    $from=Join-Path $project $payload[$relative]
    $to=Join-Path $release $relative
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($to))
    if(-not [IO.File]::Exists($to)){[IO.File]::Copy($from,$to,$false)}
    if((Get-FileHash -LiteralPath $from).Hash -ne (Get-FileHash -LiteralPath $to).Hash){throw 'Release copy mismatch'}
}
Add-Type -AssemblyName System.IO.Compression.FileSystem
Add-Type -AssemblyName System.IO.Compression
function Write-VerifiedBundle([string]$path,[string]$base,[IO.FileInfo[]]$files,[string]$prefix) {
    if([IO.File]::Exists($path)){throw 'Release archive already exists'}
    $stage=$path+'.'+[Guid]::NewGuid().ToString('N')+'.building'
    $hashes=@{}
    $zip=[IO.Compression.ZipFile]::Open($stage,[IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach($file in $files) {
            $entry=$prefix+$file.FullName.Substring($base.Length+1).Replace('\','/')
            $hashes.Add($entry,(Get-FileHash -LiteralPath $file.FullName).Hash)
            [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip,$file.FullName,$entry,[IO.Compression.CompressionLevel]::Optimal)
        }
    } finally {$zip.Dispose()}
    $zip=[IO.Compression.ZipFile]::OpenRead($stage)
    try {
        if($zip.Entries.Count -ne $hashes.Count){throw 'Archive count mismatch'}
        foreach($entry in $zip.Entries) {
            $stream=$entry.Open(); $digest=[Security.Cryptography.SHA256]::Create()
            try {$hash=[BitConverter]::ToString($digest.ComputeHash($stream)).Replace('-','')} finally {$digest.Dispose();$stream.Dispose()}
            if($hash -ne $hashes[$entry.FullName]){throw 'Archive entry mismatch'}
        }
    } finally {$zip.Dispose()}
    [IO.File]::Move($stage,$path)
    [pscustomobject]@{Archive=[IO.Path]::GetFileName($path);Entries=$hashes.Count;SHA256=(Get-FileHash -LiteralPath $path).Hash} | Format-List
}
$binFiles=@($payload.Keys | ForEach-Object { Get-Item -LiteralPath (Join-Path $release $_) } | Sort-Object FullName)
$sourceFiles=@('app.manifest','DirectDesk.ico','build.ps1','package.ps1','publish-update.ps1','README.md' | ForEach-Object {Get-Item -LiteralPath (Join-Path $project $_)})
foreach($part in @('src','checks','vendor','installer','engine')){ $sourceFiles+=@(Get-ChildItem -LiteralPath (Join-Path $project $part) -Recurse -File | Sort-Object FullName) }
if($identity.Version -ge [version]'1.12.0.0') {
    $sourceFiles=@($sourceFiles | Where-Object Name -ne 'rustdesk-1.5.3-x86_64.exe')
}
Write-VerifiedBundle (Join-Path $output ('DirectDesk-'+$releaseVersion+'-Windows-x64.zip')) $release $binFiles ''
Write-VerifiedBundle (Join-Path $output ('DirectDesk-'+$releaseVersion+'-source.zip')) $project $sourceFiles 'DirectDesk/'
