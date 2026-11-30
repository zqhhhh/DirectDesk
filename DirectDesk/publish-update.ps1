[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Package,
    [string]$Destination
)
$ErrorActionPreference='Stop'
if(!$Destination){
    $privateDestination=Join-Path $PSScriptRoot '.private-publish-location.txt'
    if(!(Test-Path -LiteralPath $privateDestination)){throw 'Specify an existing publication directory with -Destination.'}
    $Destination=[IO.File]::ReadAllText($privateDestination).Trim()
}
Add-Type -AssemblyName System.IO.Compression
$utf8=New-Object Text.UTF8Encoding($false,$true)
$packagePath=(Resolve-Path -LiteralPath $Package).ProviderPath
$name=[IO.Path]::GetFileName($packagePath)
if($name -cnotmatch '^DirectDesk-(\d+\.\d+\.\d+)-Windows-x64\.zip$'){throw 'Expected a versioned DirectDesk Windows-x64 ZIP.'}
$version=[version]$Matches[1]
if($name -cne ('DirectDesk-'+$version.ToString(3)+'-Windows-x64.zip')){throw 'Noncanonical version.'}
$built=Join-Path $PSScriptRoot 'bin\DirectDesk.exe'
$builtBytes=[IO.File]::ReadAllBytes($built)
$assembly=[Reflection.Assembly]::Load($builtBytes)
$identity=$assembly.GetName()
if($identity.Name -cne 'DirectDesk' -or $identity.Version -ne [version]($version.ToString(3)+'.0')){throw 'Build the matching application before publishing.'}
$buildStream=[IO.MemoryStream]::new($builtBytes)
try {$builtHash=(Get-FileHash -InputStream $buildStream).Hash} finally {$buildStream.Dispose()}
$nativeEntry='RustDesk/DirectDeskEngine.exe'
$nativeDigest=$null
$embeddedDigest=$assembly.GetManifestResourceStream('DirectDesk.NativeEngineDigest')
if($embeddedDigest){
    $digestReader=[IO.StreamReader]::new($embeddedDigest)
    try {$nativeDigest=$digestReader.ReadToEnd().Trim()} finally {$digestReader.Dispose()}
    if($nativeDigest -cnotmatch '\A[0-9A-F]{64}\z'){throw 'Invalid native engine digest in the verified build.'}
    if(-not $PSBoundParameters.ContainsKey('Destination')){throw 'Use -Destination with a separate local directory for a native release.'}
    if($Destination -match '\A[\\/]{2}'){throw 'Native releases must be staged in a local directory separate from the company share.'}
}
if(-not [IO.Directory]::Exists($Destination)){throw 'The dedicated publication directory does not exist.'}
$target=(Resolve-Path -LiteralPath $Destination).ProviderPath
if($nativeDigest){
    # Existing company-feed clients expect the legacy RustDesk filename.
    $directory=[IO.DirectoryInfo]::new($target)
    if($directory.Root.FullName.StartsWith('\\') -or [IO.DriveInfo]::new($directory.Root.FullName).DriveType -eq [IO.DriveType]::Network){
        throw 'Native releases must be staged in a local directory separate from the company share.'
    }
    for($current=$directory;$null -ne $current;$current=$current.Parent){
        if($current.Attributes -band [IO.FileAttributes]::ReparsePoint){throw 'Use a direct local publication directory for native releases.'}
    }
}
$keyName='DirectDesk Release Signing v1'
$provider=[Security.Cryptography.CngProvider]::MicrosoftSoftwareKeyStorageProvider
if(-not [Security.Cryptography.CngKey]::Exists($keyName,$provider)){throw 'The DirectDesk publisher key is unavailable for this Windows account.'}
$key=[Security.Cryptography.CngKey]::Open($keyName,$provider)
$rsa=[Security.Cryptography.RSACng]::new($key)
$sha=[Security.Cryptography.SHA256]::Create()
function Get-StreamDigest([IO.Stream]$Stream){[BitConverter]::ToString($sha.ComputeHash($Stream)).Replace('-','')}
function Move-ReleaseFile([string]$Source,[string]$Target,[bool]$Replace){
    $until=[DateTime]::UtcNow.AddSeconds(35)
    while($true){
        try {
            if($Replace){[IO.File]::Replace($Source,$Target,[System.Management.Automation.Language.NullString]::Value)} else {[IO.File]::Move($Source,$Target)}
            return
        } catch [IO.IOException] {
            if(($_.Exception.GetBaseException().HResult -band 65535) -notin @(32,33) -or [DateTime]::UtcNow -ge $until){throw}
            Start-Sleep -Milliseconds 400
        }
    }
}
$source=$null; $publishLock=$null
try {
    [xml]$publisher=Get-Content -LiteralPath (Join-Path $PSScriptRoot 'src\UpdatePublisher.xml') -Raw
    $public=$rsa.ExportParameters($false)
    if($key.IsMachineKey -or [int]$key.ExportPolicy -ne 0 -or $rsa.KeySize -ne 3072 -or
        [Convert]::ToBase64String($public.Modulus) -cne $publisher.RSAKeyValue.Modulus -or
        [Convert]::ToBase64String($public.Exponent) -cne $publisher.RSAKeyValue.Exponent){throw 'Wrong publisher key.'}
    $source=[IO.File]::OpenRead($packagePath)
    if($source.Length -le 0 -or $source.Length -gt 256MB){throw 'Invalid package size.'}
    $digest=Get-StreamDigest $source
    $source.Position=0
    $lines=@('DirectDesk/Windows-x64/1';$version.ToString(3);($name+'|'+$source.Length+'|'+$digest))
    $zip=[IO.Compression.ZipArchive]::new($source,[IO.Compression.ZipArchiveMode]::Read,$true)
    try {
        $vendors=@($zip.Entries | Where-Object {
            $_.FullName -ceq $nativeEntry -or $_.FullName -cmatch '\ARustDesk/rustdesk-[0-9]{1,5}\.[0-9]{1,5}\.[0-9]{1,5}-x86_64\.exe\z'
        })
        if($vendors.Count -ne 1 -or $zip.Entries.Count -ne 7){throw 'Unexpected release contents.'}
        if(($vendors[0].FullName -ceq $nativeEntry) -ne [bool]$nativeDigest){throw 'Packaged RustDesk component does not match the verified build.'}
        $required=@('DirectDesk.exe','BouncyCastle.Cryptography.dll','使用说明.md','许可证/BouncyCastle.md','许可证/QRCoder-MIT.txt','RustDesk/LICENSE.txt',$vendors[0].FullName)
        $total=0L
        foreach($relative in $required){
            $entry=$zip.GetEntry($relative)
            if($null -eq $entry -or $entry.Length -le 0 -or ($total+=$entry.Length) -gt 256MB){throw 'Missing or oversized release component.'}
            $stream=$entry.Open()
            try {$hash=Get-StreamDigest $stream} finally {$stream.Dispose()}
            if($relative -ceq 'DirectDesk.exe' -and $hash -cne $builtHash){throw 'Packaged executable differs from the verified build.'}
            if($relative -ceq $nativeEntry -and $hash -cne $nativeDigest){throw 'Packaged native engine differs from the embedded digest.'}
            $lines+=($relative+'|'+$entry.Length+'|'+$hash)
        }
    } finally {$zip.Dispose()}
    $body=$utf8.GetBytes(($lines -join [char]10)+[char]10)
    $signature=$rsa.SignData($body,[Security.Cryptography.HashAlgorithmName]::SHA256,[Security.Cryptography.RSASignaturePadding]::Pkcs1)
    $envelope=[byte[]]($utf8.GetBytes([Convert]::ToBase64String($signature)+[char]10)+$body)
    $publishLock=[IO.FileStream]::new((Join-Path $target 'publish.lock'),[IO.FileMode]::OpenOrCreate,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None,4096,[IO.FileOptions]::DeleteOnClose)
    $latest=Join-Path $target 'latest.ddm'; $hasLatest=[IO.File]::Exists($latest)
    if($hasLatest){
        $prior=[IO.File]::ReadAllBytes($latest); $split=[array]::IndexOf($prior,[byte]10)
        if($prior.Length -gt 16384 -or $split -lt 1 -or $split -gt 799){throw 'Invalid existing feed.'}
        $proof=[Convert]::FromBase64String($utf8.GetString($prior,0,$split))
        if(-not $rsa.VerifyData($prior,$split+1,$prior.Length-$split-1,$proof,[Security.Cryptography.HashAlgorithmName]::SHA256,[Security.Cryptography.RSASignaturePadding]::Pkcs1)){throw 'Invalid signature on existing feed.'}
        $oldLines=$utf8.GetString($prior,$split+1,$prior.Length-$split-1).Split([char]10)
        if($oldLines[0] -cne 'DirectDesk/Windows-x64/1' -or [version]$oldLines[1] -gt $version){throw 'Refusing to roll back the feed.'}
        if([version]$oldLines[1] -eq $version -and [Convert]::ToBase64String($prior) -cne [Convert]::ToBase64String($envelope)){throw 'This version already has a different signed release.'}
    }
    $destinationZip=Join-Path $target $name
    if(-not [IO.File]::Exists($destinationZip)){
        $stage=Join-Path $target ([guid]::NewGuid().ToString('N')+'.partial')
        try {
            $source.Position=0; $out=[IO.File]::Open($stage,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
            try {$source.CopyTo($out)} finally {$out.Dispose()}
            if((Get-FileHash -LiteralPath $stage).Hash -cne $digest){throw 'Server package verification failed.'}
            Move-ReleaseFile $stage $destinationZip $false
        } finally {if([IO.File]::Exists($stage)){[IO.File]::Delete($stage)}}
    }
    if((Get-FileHash -LiteralPath $destinationZip).Hash -cne $digest){throw 'Existing server package does not match.'}
    if(-not $hasLatest -or [version]$oldLines[1] -lt $version){
        $stage=Join-Path $target ([guid]::NewGuid().ToString('N')+'.partial')
        try {[IO.File]::WriteAllBytes($stage,$envelope); Move-ReleaseFile $stage $latest $hasLatest}
        finally {if([IO.File]::Exists($stage)){[IO.File]::Delete($stage)}}
    }
    if([Convert]::ToBase64String([IO.File]::ReadAllBytes($latest)) -cne [Convert]::ToBase64String($envelope)){throw 'Published manifest verification failed.'}
    [pscustomobject]@{Version=$version.ToString(3);Package=$name;SHA256=$digest;Components=$required.Count}
} finally {
    if($null -ne $publishLock){$publishLock.Dispose()}; if($null -ne $source){$source.Dispose()}
    $sha.Dispose(); $rsa.Dispose(); $key.Dispose()
}
