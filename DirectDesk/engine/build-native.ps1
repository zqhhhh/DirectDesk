#Requires -Version 7.2
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Checkout,
    [string]$ToolDirectory=(Join-Path $env:LOCALAPPDATA 'DirectDeskBuild')
)
$ErrorActionPreference='Stop'
$source=(Resolve-Path -LiteralPath $Checkout).Path
$tool=(Resolve-Path -LiteralPath $ToolDirectory).Path
if((git -C $source rev-parse HEAD) -cne '95cca3f661f635b3cc85c04935fe8d96d8f432ef'){
    throw 'The engine checkout must use the pinned RustDesk 1.5.3 commit.'
}
$common=Join-Path $source 'libs\hbb_common'
if((git -C $common rev-parse HEAD) -cne 'fae47e024dd83cef6aaecde0aa7d11731df11649'){
    throw 'The engine checkout must use the pinned protocol submodule.'
}
$programFilesX86=[Environment]::GetEnvironmentVariable('ProgramFiles(x86)')
$locator=Join-Path $programFilesX86 'Microsoft Visual Studio\Installer\vswhere.exe'
$vs=@(& $locator -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath)[0]
if(!$vs){
    $vs=@(& $locator -all -products '*' -property installationPath) |
        Where-Object {Test-Path -LiteralPath (Join-Path $_ 'VC\Auxiliary\Build\vcvars64.bat')} | Select-Object -First 1
}
if(!$vs){throw 'Microsoft C++ Build Tools must finish installing.'}
$environment=Join-Path $vs 'Common7\Tools\Launch-VsDevShell.ps1'
& $environment -Arch amd64 -HostArch amd64 -SkipAutomaticLocation
$clang=@((Join-Path $tool 'llvm\bin'),(Join-Path $vs 'VC\Tools\Llvm\x64\bin'),(Join-Path $vs 'VC\Tools\Llvm\bin')) |
    Where-Object {Test-Path -LiteralPath (Join-Path $_ 'libclang.dll')} | Select-Object -First 1
if(!$clang){throw 'The installed Clang compiler does not have libclang.dll.'}
$env:LIBCLANG_PATH=$clang
$env:VCPKG_ROOT=Join-Path $tool 'vcpkg'
$env:VCPKGRS_TRIPLET='x64-windows-static'
$env:RUSTUP_HOME=Join-Path $tool 'rustup'
$env:CARGO_HOME=Join-Path $tool 'cargo'
$env:CARGO_TARGET_DIR=Join-Path $tool 'target'
$env:CARGO_NET_RETRY='4'
$env:CARGO_HTTP_MULTIPLEXING='false'
$env:CARGO_NET_GIT_FETCH_WITH_CLI='true'
$nativeFlags=@('-Ctarget-feature=+crt-static',('--remap-path-prefix='+$env:CARGO_HOME+'=/cargo'),
    ('--remap-path-prefix='+$source+'=/rustdesk'),('--remap-path-prefix='+$tool+'=/build'))
$env:CARGO_ENCODED_RUSTFLAGS=$nativeFlags -join [char]31
$checkoutPaths=Join-Path $env:CARGO_HOME 'git\checkouts'
$env:CFLAGS_x86_64_pc_windows_msvc='/d1trimfile:"'+$checkoutPaths+'"'
$env:CL=($env:CL+' /d1trimfile:"'+$checkoutPaths+'"').Trim()
$env:Path=(Join-Path $env:CARGO_HOME 'bin')+';'+$env:Path
$cargo=Join-Path $env:CARGO_HOME 'bin\cargo.exe'
foreach($header in @('aom\aom_codec.h','vpx\vpx_codec.h','libyuv.h','opus\opus.h','jpeglib.h')){
    if(!(Test-Path -LiteralPath (Join-Path $env:VCPKG_ROOT ('installed\x64-windows-static\include\'+$header)))){
        throw "Native codec build is missing $header."
    }
}
Push-Location -LiteralPath $source
try {
    & $cargo +1.90.0 build --locked --release --bin DirectDeskEngine --features directdesk_native --target x86_64-pc-windows-msvc
    if($LASTEXITCODE){throw "Native engine build failed ($LASTEXITCODE)."}
} finally { Pop-Location }
$binary=Get-Item -LiteralPath (Join-Path $env:CARGO_TARGET_DIR 'x86_64-pc-windows-msvc\release\DirectDeskEngine.exe')
$probe=[Diagnostics.ProcessStartInfo]::new($binary.FullName,'probe')
$probe.UseShellExecute=$false
$probe.CreateNoWindow=$true
$probe.RedirectStandardInput=$true
$probe.RedirectStandardOutput=$true
$probe.StandardInputEncoding=[Text.UTF8Encoding]::new($false)
$process=[Diagnostics.Process]::Start($probe)
try {
    $process.StandardInput.WriteLine('DIRECTDESK/1')
    $process.StandardInput.Close()
    if(!$process.WaitForExit(5000) -or $process.ExitCode -ne 0){throw 'Native engine probe did not exit cleanly.'}
    $data=[IO.BinaryReader]::new($process.StandardOutput.BaseStream)
    try {
        $length=$data.ReadInt32()
        if($length -lt 2 -or $length -gt 256 -or $data.ReadByte() -ne 0){throw 'Invalid native engine probe message.'}
        $body=$data.ReadBytes($length-1)
        if($body.Length -ne ($length-1)){throw 'Truncated native engine probe response.'}
        $response=[Text.Encoding]::UTF8.GetString($body) | ConvertFrom-Json
        if($response.event -cne 'hello' -or $response.mode -cne 'probe' -or $response.protocol -ne 1){throw 'Unexpected native engine protocol.'}
    } finally { $data.Dispose() }
} finally {
    if(!$process.HasExited){$process.Kill()}
    $process.Dispose()
}
$binary
