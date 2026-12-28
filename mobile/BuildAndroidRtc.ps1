#requires -Version 7.0
# Build the native counterpart of DataChannelDotnet 1.3.1 for the MAUI client.
# v0.25 changed the C ABI of rtcConfiguration. Review that layout before updating.
[CmdletBinding()]
param(
    [string]$AndroidSdk = $env:ANDROID_SDK_ROOT,
    [ValidateRange(1, 16)][int]$Jobs = 2,
    [switch]$VerifyOnly
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (!$AndroidSdk) { $AndroidSdk = $env:ANDROID_HOME }
if (!$AndroidSdk -and $IsWindows) { $AndroidSdk = Join-Path $env:LOCALAPPDATA 'Android/Sdk' }
if (!$AndroidSdk) { throw 'Specify -AndroidSdk or ANDROID_SDK_ROOT.' }

$sdk = (Resolve-Path -LiteralPath $AndroidSdk).Path
$ndk = Join-Path $sdk 'ndk/27.1.12297006'
$tools = Join-Path $sdk 'cmake/3.22.1/bin'
$hostTag = if ($IsWindows) { 'windows-x86_64' } elseif ($IsLinux) { 'linux-x86_64' } else { 'darwin-x86_64' }
$ext = if ($IsWindows) { '.exe' } else { '' }
$toolchain = Join-Path $ndk 'build/cmake/android.toolchain.cmake'
$cmake = Join-Path $tools "cmake$ext"
$ninja = "$tools/ninja$ext"
$llvm = Join-Path $ndk "toolchains/llvm/prebuilt/$hostTag/bin"
$strip = Join-Path $llvm "llvm-strip$ext"
$reader = Join-Path $llvm "llvm-readelf$ext"
foreach ($path in @($toolchain, $cmake, $ninja, $strip, $reader)) {
    if (!(Test-Path -LiteralPath $path -PathType Leaf)) { throw "Required Android SDK tool missing at $path" }
}

function Assert-AndroidRtcSource([string]$Name, [string]$Revision) {
    $head = git -C $Name rev-parse HEAD
    if ($LASTEXITCODE -ne 0 -or $head -ne $Revision) { throw "Unexpected source revision in $Name." }
    $changes = git -C $Name status --porcelain --ignore-submodules=none
    if ($LASTEXITCODE -ne 0 -or $changes) { throw "Local changes in $Name. Use a clean source tree." }
}

function Get-AndroidRtcSource([string]$Name, [string]$Remote, [string]$Tag, [string]$Revision, [string[]]$Modules) {
    if (!$VerifyOnly -and !(Test-Path -LiteralPath "$Name/.git")) {
        git -c advice.detachedHead=false clone --depth 1 --branch $Tag $Remote $Name
        if ($LASTEXITCODE -ne 0) { throw "Cannot fetch $Name." }
    }
    Assert-AndroidRtcSource $Name $Revision
    foreach ($module in $Modules) {
        if (!$VerifyOnly -and !(Test-Path -LiteralPath "$Name/$module/.git")) {
            git -C $Name submodule update --init --depth 1 -- $module
            if ($LASTEXITCODE -ne 0) { throw "Cannot fetch $module." }
        }
        $commit = git -C $Name rev-parse "HEAD:$module"
        if ($LASTEXITCODE -ne 0 -or !$commit) { throw "Unpinned submodule $module." }
        Assert-AndroidRtcSource "$Name/$module" $commit
    }
}

function Invoke-AndroidRtcBuild([string[]]$Arguments, [string]$Log) {
    & $cmake @Arguments *> $Log
    if ($LASTEXITCODE -ne 0) {
        Get-Content -LiteralPath $Log -Tail 25
        throw "Native build failed. See $root/$Log."
    }
    Get-Content -LiteralPath $Log -Tail 2
}

$root = (New-Item -Path (Join-Path $PSScriptRoot '../output/multi-platform/rtc-arm64') -ItemType Directory -Force).FullName
Push-Location -LiteralPath $root
try {
    Get-AndroidRtcSource 'rtc24' 'https://github.com/paullouisageneau/libdatachannel.git' 'v0.24.9' 'bdd115e4f8f303591cb8d1932efed4375036a112' @('deps/libjuice', 'deps/usrsctp', 'deps/plog')
    Get-AndroidRtcSource 'tls' 'https://github.com/Mbed-TLS/mbedtls.git' 'mbedtls-3.6.8' '82e69999f91126589a28b70dd75b69fbcabe2711' @('framework')
    $out = Join-Path $root 'dist/arm64-v8a'
    $binary = Join-Path $out 'libdatachannel.so'
    $prefix = "$root/prefix"
    # Match the DTLS extension defined by the upstream WebRTC build on both sides of the ABI.
    $flags = '-DMBEDTLS_SSL_DTLS_SRTP "-ffile-prefix-map=' + $root.Replace('\','/') + '=." "-ffile-prefix-map=' + $ndk.Replace('\','/') + '=ndk"'
    $common = @(
        '-G', 'Ninja', "-DCMAKE_MAKE_PROGRAM=$ninja", "-DCMAKE_TOOLCHAIN_FILE=$toolchain",
        '-DANDROID_ABI=arm64-v8a', '-DANDROID_PLATFORM=android-26', '-DANDROID_SUPPORT_FLEXIBLE_PAGE_SIZES=ON',
        "-DCMAKE_C_FLAGS=$flags", "-DCMAKE_CXX_FLAGS=$flags", '-DANDROID_STL=c++_static', '-DCMAKE_BUILD_TYPE=Release', '-DCMAKE_POSITION_INDEPENDENT_CODE=ON'
    )
    # Only the existing upstream DTLS, SCTP and ICE transports are needed.
    $tlsFlags = @(
        "-DCMAKE_INSTALL_PREFIX=$prefix", '-DENABLE_PROGRAMS=OFF', '-DENABLE_TESTING=OFF',
        '-DMBEDTLS_FATAL_WARNINGS=OFF', '-DUSE_SHARED_MBEDTLS_LIBRARY=OFF', '-DUSE_STATIC_MBEDTLS_LIBRARY=ON'
    )
    if ($VerifyOnly) {
        $candidate = $binary
    } else {
        Invoke-AndroidRtcBuild (@('-S', 'tls', '-B', 'build-tls') + $common + $tlsFlags) 'tls-configure.log'
        Invoke-AndroidRtcBuild @('--build', 'build-tls', '--target', 'install', '--parallel', $Jobs) 'tls-build.log'
        $rtcFlags = @(
            "-DMbedTLS_INCLUDE_DIR=$prefix/include", "-DMbedTLS_LIBRARY=$prefix/lib/libmbedtls.a",
            "-DMbedCrypto_LIBRARY=$prefix/lib/libmbedcrypto.a", "-DMbedX509_LIBRARY=$prefix/lib/libmbedx509.a",
            '-DUSE_MBEDTLS=ON', '-DNO_MEDIA=ON', '-DNO_WEBSOCKET=ON', '-DNO_EXAMPLES=ON', '-DNO_TESTS=ON',
            '-DBUILD_SHARED_LIBS=ON', '-DBUILD_SHARED_DEPS_LIBS=OFF',
            '-DCMAKE_SHARED_LINKER_FLAGS=-Wl,-z,max-page-size=16384 -Wl,--exclude-libs,ALL'
        )
        Invoke-AndroidRtcBuild (@('-S', 'rtc24', '-B', 'build-rtc') + $common + $rtcFlags) 'rtc-configure.log'
        Invoke-AndroidRtcBuild @('--build', 'build-rtc', '--target', 'datachannel', '--parallel', $Jobs) 'rtc-build.log'

        $out = (New-Item -ItemType Directory -Force -Path 'dist/arm64-v8a').FullName
        $candidate = Join-Path $out 'libdatachannel.partial'
        & $strip --strip-unneeded -o $candidate 'build-rtc/libdatachannel.so'
        if ($LASTEXITCODE -ne 0) { throw 'Cannot strip libdatachannel.' }
    }
    $elf = & $reader --wide --file-header --program-headers --dynamic --dyn-syms $candidate
    if ($LASTEXITCODE -ne 0 -or !($elf -match 'Machine:\s+AArch64') -or
        !($elf -match 'SONAME.*\[libdatachannel\.so\]')) { throw 'Expected Android ARM64 libdatachannel.so.' }
    $segments = @($elf -match '^\s*LOAD\s+')
    if (!$segments.Count -or ($segments -notmatch '\s0x4000\s*$')) { throw 'Incorrect ELF page alignment.' }
    foreach ($line in ($elf -cmatch '\(NEEDED\)')) {
        if ($line -notmatch '\[lib(c|m|dl|log|android)\.so\]') { throw "Unexpected dependency $line" }
    }
    foreach ($entry in @('rtcCreatePeerConnection', 'rtcDeletePeerConnection', 'rtcCreateDataChannel',
        'rtcSetLocalDescription', 'rtcSetRemoteDescription', 'rtcSetMessageCallback', 'rtcSendMessage')) {
        if (!($elf -match "\s$entry$")) { throw "Required symbol $entry missing." }
    }
    $digest = Get-FileHash -LiteralPath $candidate -Algorithm SHA256
    $notice = Join-Path $ndk 'NOTICE.toolchain'
    $noticeOut = Join-Path $out 'NOTICE.toolchain'
    if ($VerifyOnly) {
        if ((Get-Content -LiteralPath "$binary.sha256" -Raw).Trim() -cne $digest.Hash -or
            (Get-FileHash -LiteralPath $notice).Hash -ne (Get-FileHash -LiteralPath $noticeOut).Hash) {
            throw 'Android WebRTC binary or NDK notice has changed.'
        }
    } else {
        Copy-Item -LiteralPath $notice -Destination $noticeOut
        [IO.File]::Move($candidate, $binary, $true)
        [IO.File]::WriteAllText("$binary.sha256", $digest.Hash, [Text.Encoding]::ASCII)
    }
    Get-FileHash -LiteralPath $binary -Algorithm SHA256
}
finally {
    Pop-Location
}
