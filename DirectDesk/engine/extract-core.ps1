#Requires -Version 7.2
[CmdletBinding()]
param(
    [string]$PortableExe = (Join-Path $PSScriptRoot '..\vendor\RustDesk\rustdesk-1.5.3-x86_64.exe'),
    [Parameter(Mandatory)][string]$OutputDirectory
)

$ErrorActionPreference = 'Stop'
$stockVersion = '1.5.3'
$stockLength = 26233712
$stockSha256 = '523BA0EFBF62A21739961B62C7DAAFFB44D3DA86139C546B364FD4E1333ED249'
$libraryName = 'librustdesk.dll'

# The pinned stock release uses the built-in data blob. Format:
# https://github.com/rustdesk/rustdesk/blob/1.5.3/libs/portable/src/bin_reader.rs
$blobStart = 393666
$endMarker = 25793186
$marker = 'rustdesk'
$launchName = '.\rustdesk.exe'
$utf8 = [Text.UTF8Encoding]::new($false,$true)
$ascii = [Text.Encoding]::ASCII

function Read-BigEndianLength([byte[]]$Bytes,[int]$Offset) {
    return (([long]$Bytes[$Offset] -shl 24) -bor ([long]$Bytes[$Offset + 1] -shl 16) -bor
            ([long]$Bytes[$Offset + 2] -shl 8) -bor [long]$Bytes[$Offset + 3])
}

$path = (Resolve-Path -LiteralPath $PortableExe).ProviderPath
$file = [IO.File]::Open($path,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
try {
    if ($file.Length -ne $stockLength) { throw "Unexpected stock portable size for RustDesk $stockVersion." }
    $reader = [IO.BinaryReader]::new($file)
    try { $portable = $reader.ReadBytes($stockLength) } finally { $reader.Dispose() }
} finally { $file.Dispose() }
if ($portable.Length -ne $stockLength -or
    [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($portable)) -cne $stockSha256) {
    throw "The portable program is not the pinned official RustDesk $stockVersion x64 release."
}

Add-Type -AssemblyName System.Reflection.Metadata
$image = [IO.MemoryStream]::new($portable,$false)
try {
    $pe = [System.Reflection.PortableExecutable.PEReader]::new($image)
    try {
        $section = @($pe.PEHeaders.SectionHeaders | Where-Object Name -eq '.rdata')
        if ($section.Count -ne 1 -or $blobStart -lt $section[0].PointerToRawData -or
            $endMarker + $marker.Length + $launchName.Length -gt $section[0].PointerToRawData + $section[0].SizeOfRawData) {
            throw 'The stock blob is outside the expected read-only PE section.'
        }
    } finally { $pe.Dispose() }
} finally { $image.Dispose() }
if ($ascii.GetString($portable,$blobStart,$marker.Length) -cne $marker -or
    $ascii.GetString($portable,$endMarker,$marker.Length) -cne $marker -or
    $utf8.GetString($portable,$endMarker + $marker.Length,$launchName.Length) -cne $launchName) {
    throw 'The stock blob markers or final record are invalid.'
}

$offset = $blobStart + $marker.Length
$paths = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
$libraryOffset = -1
while ($offset -lt $endMarker) {
    if ($endMarker - $offset -lt 4 -or $paths.Count -ge 256) { throw 'Invalid stock blob entry count or header length.' }
    $pathLength = Read-BigEndianLength $portable $offset
    $offset += 4
    if ($pathLength -lt 1 -or $pathLength -gt 1024 -or $pathLength -gt $endMarker - $offset - 4) {
        throw 'Invalid stock blob path length.'
    }
    $relative = $utf8.GetString($portable,$offset,[int]$pathLength).Replace('\','/')
    $offset += [int]$pathLength
    if ($relative.StartsWith('./',[StringComparison]::Ordinal)) { $relative = $relative.Substring(2) }
    foreach ($part in $relative.Split('/')) {
        if ($part.Length -eq 0 -or $part -in @('.','..') -or $part -match '[\x00-\x1F:<>|"?*]|[. ]$' -or
            $part -match '^(CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³])(?:\.|$)') {
            throw 'An unsafe archive path was found.'
        }
    }
    if (!$paths.Add($relative)) { throw 'The stock blob has duplicate paths.' }

    $compressedLength = Read-BigEndianLength $portable $offset
    $offset += 4
    if ($compressedLength -lt 1 -or $compressedLength -gt $endMarker - $offset - 32) {
        throw 'Invalid stock blob compressed length.'
    }
    $digest = $ascii.GetString($portable,$offset + [int]$compressedLength,32)
    if ($digest -cnotmatch '\A[0-9a-f]{32}\z') { throw 'Invalid stock blob entry digest.' }
    if ($relative -ceq $libraryName) {
        $libraryOffset = $offset
        $libraryLength = [int]$compressedLength
        $libraryMd5 = $digest
    }
    $offset += [int]$compressedLength + 32
}
if ($offset -ne $endMarker -or $paths.Count -ne 104 -or $libraryOffset -lt 0) {
    throw "The pinned payload does not contain the expected root $libraryName entry."
}

$compressed = [IO.MemoryStream]::new($portable,$libraryOffset,$libraryLength,$false)
try {
    $brotli = [IO.Compression.BrotliStream]::new($compressed,[IO.Compression.CompressionMode]::Decompress)
    try {
        $library = [IO.MemoryStream]::new()
        try {
            $block = [byte[]]::new(65536)
            $maxLibraryBytes = 128MB
            while (($read = $brotli.Read($block,0,$block.Length)) -gt 0) {
                if ($library.Length + $read -gt $maxLibraryBytes) { throw 'The core library exceeds the extraction size limit.' }
                $library.Write($block,0,$read)
            }
            $bytes = $library.ToArray()
        } finally { $library.Dispose() }
    } finally { $brotli.Dispose() }
} finally { $compressed.Dispose() }

if ([Convert]::ToHexString([Security.Cryptography.MD5]::HashData($bytes)).ToLowerInvariant() -cne $libraryMd5) {
    throw 'The extracted core differs from the checksum in the verified payload.'
}
$image = [IO.MemoryStream]::new($bytes,$false)
try {
    $pe = [System.Reflection.PortableExecutable.PEReader]::new($image)
    try {
        $header = $pe.PEHeaders.CoffHeader
        if ($null -eq $pe.PEHeaders.PEHeader -or
            $header.Machine -ne [System.Reflection.PortableExecutable.Machine]::Amd64 -or
            ($header.Characteristics -band [System.Reflection.PortableExecutable.Characteristics]::Dll) -eq 0) {
            throw 'The extracted payload is not a Windows x64 DLL.'
        }
    } finally { $pe.Dispose() }
} finally { $image.Dispose() }

$destination = [IO.Path]::GetFullPath($ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory))
for ($folder = [IO.DirectoryInfo]::new($destination); $null -ne $folder; $folder = $folder.Parent) {
    if ($folder.Exists -and ($folder.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
        throw 'Choose an output location without redirected directories.'
    }
}
[void][IO.Directory]::CreateDirectory($destination)
$output = Join-Path $destination $libraryName
$staged = Join-Path $destination ('.extract-core-' + [guid]::NewGuid().ToString('N') + '.partial')
try {
    $stream = [IO.File]::Open($staged,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
    try { $stream.Write($bytes,0,$bytes.Length) } finally { $stream.Dispose() }
    [IO.File]::Move($staged,$output)
} finally {
    if ([IO.File]::Exists($staged)) { [IO.File]::Delete($staged) }
}
[pscustomobject]@{
    RustDeskVersion = $stockVersion
    PortableSha256 = $stockSha256
    Library = $output
    Length = $bytes.Length
    LibrarySha256 = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes))
}
