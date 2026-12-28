#requires -Version 7.4
<#
.SYNOPSIS
    Publish the self-contained Windows x64 desktop and its workers, then verify the MSI.
.EXAMPLE
    .\build-installer.ps1 -Configuration Release
.EXAMPLE
    .\build-installer.ps1 -OutputDirectory 'D:\Releases\InfiniteGPU 2.0.0.0' -WhatIf
#>
[CmdletBinding(SupportsShouldProcess)]
param(
    [ValidateSet('Release', 'Debug')][string]$Configuration = 'Release',
    [ValidateSet('x64')][string]$Platform = 'x64',
    [string]$OutputDirectory,
    [string]$PreviousMsi,
    [string]$CaptureCache,
    [switch]$NoRestore
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Invoke-InfiniteDotNet([string[]]$Arguments) {
    & $dotnet @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet $($Arguments[0]) failed with exit code $LASTEXITCODE."
    }
}

function Assert-InfinitePackageSearch([string]$Path) {
    # Ignore machine state and allow only the standard, read-only prerequisite lookup.
    # An MSI may have every expected file and still fail before LaunchConditions (e.g. error 2228).
    $engine = New-Object -ComObject WindowsInstaller.Installer
    try {
        $engine.UILevel = 2
        $session = $engine.OpenPackage($Path, 1)
        try {
            $result = $session.DoAction('AppSearch')
            if ($result -ne 1) { throw "Windows Installer failed to run AppSearch (status $result)." }
        } finally { [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($session) }
    } finally { [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($engine) }
}

function Assert-InfiniteFile([string]$Directory, [string]$Name) {
    $path = Join-Path $Directory $Name
    if (-not [System.IO.File]::Exists($path) -or [System.IO.FileInfo]::new($path).Length -eq 0) {
        throw "Missing or empty published file $path."
    }
}

if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT -or -not [Environment]::Is64BitOperatingSystem) {
    throw 'Windows x64 is required to build the MSI.'
}
$dotnet = (Get-Command dotnet.exe -CommandType Application | Select-Object -First 1).Source
$desktopRoot = Split-Path -Parent $PSScriptRoot
$repo = Split-Path -Parent $desktopRoot
$version = & (Join-Path $repo 'update-version.ps1') -Check
$installer = Join-Path $desktopRoot 'InfiniteGPU.Installer'
$project = Join-Path $PSScriptRoot 'InfiniteGPU.Desktop\InfiniteGPU.Desktop.csproj'
$builder = Join-Path $installer 'bin\Release\net11.0-windows\InfiniteGPU.Installer.dll'
if (-not $OutputDirectory) { $OutputDirectory = Join-Path $installer "bin\$Configuration\$Platform\$version" }
$release = [System.IO.Path]::TrimEndingDirectorySeparator(
    $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory))
if ([System.IO.File]::Exists($release) -or
    ([System.IO.Directory]::Exists($release) -and [System.IO.Directory]::GetFileSystemEntries($release).Length -gt 0)) {
    throw "Choose a new or empty output directory. Existing release preserved at $release."
}
$previous = @()
if ($PreviousMsi) {
    $old = Get-Item -LiteralPath $PreviousMsi -ErrorAction Stop
    if ($old.PSIsContainer -or $old.Extension -ne '.msi') { throw 'PreviousMsi must be an existing MSI file.' }
    $previous = @('--previous', $old.FullName)
}
$session = [guid]::NewGuid().ToString('N')
$publish = Join-Path $installer "bin\$Configuration\published\$version-$session"
if (-not $PSCmdlet.ShouldProcess($release, "Build and verify InfiniteGPU Desktop $version for Windows x64")) { return }
$signer = Join-Path $installer 'ReleaseSigning.ps1'
Assert-InfiniteFile $installer 'ReleaseSigning.ps1'
$stagedRelease = Join-Path (Split-Path -Parent $release) ".InfiniteGPU-signed-$session"

$common = @('-m:1', '--verbosity', 'minimal')
if ($NoRestore) { $common += '--no-restore' }
Write-Host "Publishing desktop and workers to $publish"
$publishArguments = @(
    'publish', $project, '-c', $Configuration, '-r', 'win-x64', '--self-contained', 'true',
    '-o', $publish, '-p:Platform=x64', '-p:PublishProfile=win-x64', '-p:PublishReadyToRun=false',
    '-p:WindowsPackageType=None', '-p:WindowsAppSDKSelfContained=true',
    '-p:PublishSingleFile=false', '-p:PublishTrimmed=false', '-p:EnableLanguageNode=true',
    '-p:DebugType=None', '-p:DebugSymbols=false', '-p:GenerateAppxPackageOnBuild=false'
)
Invoke-InfiniteDotNet ($publishArguments + $common)
Assert-InfiniteFile $publish 'Language\InfiniteGPU.Pipelines.dll'
Assert-InfiniteFile $publish 'Language\Licenses\CMUdict.txt'

# The private interpreter is an image of reviewed wheels, never the developer's site-packages.
$image = Join-Path $publish 'Capture'
$python = (Get-Command python.exe -CommandType Application | Select-Object -First 1).Source
$capture = @('-I', (Join-Path $repo 'tools\package_capture.py'), $image, '--installed')
if ($CaptureCache) {
    $directory = (Get-Item -LiteralPath $CaptureCache -ErrorAction Stop)
    if (-not $directory.PSIsContainer) { throw 'CaptureCache must contain the pinned interpreter and wheels.' }
    $capture += @('--cache', $directory.FullName)
}
if ($NoRestore -or $CaptureCache) { $capture += '--offline' }
& $python @capture
if ($LASTEXITCODE -ne 0) { throw 'Could not build the isolated model converter.' }
Assert-InfiniteFile $publish 'Capture\Runtime\python.exe'
Assert-InfiniteFile $publish 'Capture\Runtime\desktop.py'
Assert-InfiniteFile $publish 'Capture\Runtime\RUNTIME-NOTICES.txt'
Assert-InfiniteFile $publish 'Capture\runtime.index'
Assert-InfiniteFile $publish 'Capture\runtime.sha256'

# Keep the relauncher independent of the .NET runtime that Windows Installer will replace.
$updater = Join-Path $PSScriptRoot 'InfiniteGPU.Updater\InfiniteGPU.Updater.csproj'
$helper = Join-Path $installer "bin\$Configuration\updater\$version-$session"
Invoke-InfiniteDotNet (@('publish', $updater, '-c', 'Release', '-r', 'win-x64', '--self-contained', 'true',
    '-p:PublishAot=true', "-p:Version=$version", "-p:FileVersion=$version", '-o', $helper) + $common)
Assert-InfiniteFile $helper 'InfiniteGPU.Updater.exe'
[System.IO.File]::Copy((Join-Path $helper 'InfiniteGPU.Updater.exe'), (Join-Path $publish 'InfiniteGPU.Updater.exe'))

foreach ($hostPath in 'InfiniteGPU.Desktop', 'InfiniteGPU.Inference.Worker',
    'Training\InfiniteGPU.Training.Worker', 'Language\InfiniteGPU.Node', 'Python\InfiniteGPU.Python.Worker') {
    foreach ($suffix in '.exe', '.dll', '.deps.json', '.runtimeconfig.json') {
        Assert-InfiniteFile $publish "$hostPath$suffix"
    }
}
foreach ($required in @(
    'Assets\logo-blue.ico', 'Assets\ErrorPage.html', 'appsettings.json', 'License.rtf',
    'InfiniteGPU.WindowsRelease.dll', 'InfiniteGPU.Desktop.Execution.dll', 'InfiniteGPU.Desktop.Models.dll',
    'InfiniteGPU.Desktop.Workers.dll', 'InfiniteGPU.Desktop.Windows.dll',
    'coreclr.dll', 'Microsoft.ui.xaml.dll', 'Microsoft.WindowsAppRuntime.dll', 'WinRT.Runtime.dll',
    'WebView2Loader.dll', 'Microsoft.Web.WebView2.Core.dll', 'Microsoft.Web.WebView2.Core.Projection.dll',
    'DirectML.dll', 'Microsoft.ML.OnnxRuntime.dll', 'onnxruntime.dll', 'onnxruntime_providers_shared.dll',
    'InfiniteGPU.Inference.Worker.Cpu.dll', 'InfiniteGPU.Inference.Worker.Cpu.LICENSE.txt',
    'InfiniteGPU.Inference.Worker.Cpu.ThirdPartyNotices.txt',
    'OpenCvSharp.dll', 'OpenCvSharpExtern.dll',
    'InfiniteGPU.Isolation.Worker.dll', 'InfiniteGPU.Isolation.Windows.dll',
    'InfiniteGPU.Runtime.Training.dll', 'Training\InfiniteGPU.Runtime.Training.dll',
    'Training\InfiniteGPU.ModelContracts.dll', 'Training\InfiniteGPU.Runtime.dll', 'Training\InfiniteGPU.Operators.dll',
    'Training\InfiniteGPU.Formats.Checkpoints.dll',
    'Training\InfiniteGPU.Isolation.Worker.dll', 'Python\InfiniteGPU.Isolation.Worker.dll',
    'Language\InfiniteGPU.Isolation.Worker.dll', 'Language\InfiniteGPU.Isolation.Windows.dll',
    'Training\coreclr.dll', 'Training\Microsoft.ML.OnnxRuntime.dll',
    'Python\coreclr.dll', 'Python\InfiniteGPU.PythonBridge.dll', 'Python\InfiniteGPU.Runtime.PyTorch.dll',
    'InfiniteGPU.Formats.Media.dll', 'InfiniteGPU.Runtime.Media.dll',
    'InfiniteGPU.Runtime.Dxgi.dll', 'InfiniteGPU.Runtime.Windows.dll', 'InfiniteGPU.Isolation.PyTorch.dll',
    'InfiniteGPU.Formats.HuggingFace.dll', 'InfiniteGPU.Formats.Tokenizers.dll',
    'InfiniteGPU.Operators.dll', 'InfiniteGPU.Formats.Checkpoints.dll', 'InfiniteGPU.Formats.PyTorch.dll',
    'InfiniteGPU.Formats.Onnx.Graph.dll', 'InfiniteGPU.Runtime.OnnxRuntime.Admission.dll',
    'InfiniteGPU.ClientBridge.dll', 'InfiniteGPU.Formats.Onnx.Training.dll', 'Google.FlatBuffers.dll',
    'InfiniteGPU.Runtime.Delegation.dll', 'InfiniteGPU.Runtime.PyTorch.dll', 'InfiniteGPU.Runtime.OnnxRuntime.dll',
    'Training\onnxruntime.dll', 'Training\onnxruntime_providers_shared.dll',
    'Language\coreclr.dll', 'Language\InfiniteGPU.DirectX.dll', 'Language\InfiniteGPU.Language.dll',
    'Language\InfiniteGPU.Formats.Media.dll', 'Language\InfiniteGPU.Runtime.Media.dll',
    'Language\InfiniteGPU.Runtime.Tokenizers.dll', 'Language\InfiniteGPU.Formats.Tokenizers.dll',
    'Language\InfiniteGPU.Formats.HuggingFace.dll', 'Language\InfiniteGPU.Formats.Checkpoints.dll',
    'Language\InfiniteGPU.Compute.dll', 'Language\InfiniteGPU.Peer.dll',
    'Language\OpenCvSharp.dll', 'Language\OpenCvSharpExtern.dll', 'Language\SkiaSharp.dll', 'Language\libSkiaSharp.dll',
    'Language\torch_cpu.dll', 'Language\torch.dll', 'Language\LibTorchSharp.dll', 'Language\c10.dll',
    'Language\libiomp5md.dll', 'Language\Tokenizers.HuggingFace.dll', 'Language\tokenizers_proto.dll',
    'Language\DataChannelDotnet.dll', 'Language\datachannel.dll', 'Language\libssl-3-x64.dll', 'Language\libcrypto-3-x64.dll'
)) { Assert-InfiniteFile $publish $required }
foreach ($binaryDirectory in $publish, (Join-Path $publish 'Language')) {
    if ([System.IO.Directory]::GetFiles($binaryDirectory, 'opencv_videoio_ffmpeg*_64.dll').Length -ne 1) {
        throw "Expected one x64 FFmpeg plugin for OpenCV in $binaryDirectory."
    }
}
$exe = Join-Path $publish 'InfiniteGPU.Desktop.exe'
$info = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($exe)
$actual = @($info.FileMajorPart, $info.FileMinorPart, $info.FileBuildPart, $info.FilePrivatePart) -join '.'
if ($actual -ne $version) { throw "Desktop FileVersion $actual differs from $version." }

Invoke-InfiniteDotNet (@('build', (Join-Path $installer 'InfiniteGPU.Installer.csproj'), '-c', 'Release') + $common)
$cacheLine = & $dotnet nuget locals global-packages --list --force-english-output
if ($LASTEXITCODE -ne 0) { throw 'NuGet global package folder unavailable.' }
$cache = ($cacheLine | Where-Object { $_ -match '^global-packages:\s*' }) -replace '^global-packages:\s*', ''
if (-not $cache -or -not [System.IO.Directory]::Exists($cache)) { throw 'Invalid NuGet package folder.' }
Invoke-InfiniteDotNet @($builder, 'notices', '--source', $publish, '--packages', $cache)
Assert-InfiniteFile $publish 'ThirdPartyNotices\Index.txt'
Assert-InfiniteFile $publish 'ThirdPartyNotices\NativeComponents.txt'
Assert-InfiniteFile $publish 'ThirdPartyNotices\COPYING.LGPLv2.1'
Assert-InfiniteFile $publish 'ThirdPartyNotices\LICENSE-usrsctp.txt'
Assert-InfiniteFile $publish 'ThirdPartyNotices\LICENSE-Protobuf.txt'
Assert-InfiniteFile $publish 'ThirdPartyNotices\LICENSE-MIT.txt'

$runtimeArgs = @($builder, 'vc-runtime', '--source', $publish)
if (-not [string]::IsNullOrWhiteSpace($env:INFINITEGPU_VC_REDIST_VSIX)) {
    $runtimeArgs += @('--archive', $env:INFINITEGPU_VC_REDIST_VSIX)
}
Invoke-InfiniteDotNet $runtimeArgs
Assert-InfiniteFile $publish 'ThirdPartyNotices\Microsoft-Visual-Cpp.txt'

Invoke-InfiniteDotNet (@($builder, 'build', '--source', $publish, '--output', $stagedRelease) + $previous)
$fileName = "InfiniteGPU.Desktop-$version-x64.msi"
$msi = Join-Path $stagedRelease $fileName
Assert-InfinitePackageSearch $msi
& $signer -Operation Sign -Directory $stagedRelease
if (-not $?) { throw 'Manifest signing failed.' }
& $signer -Operation Verify -Directory $stagedRelease
if (-not $?) { throw 'The manifest signature could not be verified.' }
$manifest = Join-Path $stagedRelease 'release.json'
$signature = Join-Path $stagedRelease 'release.json.sig'
if ([System.IO.FileInfo]::new($signature).Length -ne 64 -or
    [System.IO.Directory]::GetFileSystemEntries($stagedRelease).Length -ne 3) {
    throw 'Expected an MSI, release.json and a 64-byte release.json.sig.'
}
$metadata = Get-Content -Raw -LiteralPath $manifest -Encoding UTF8 | ConvertFrom-Json
if ($metadata.version -cne $version -or $metadata.fileName -cne [System.IO.Path]::GetFileName($msi) -or
    $metadata.size -ne [System.IO.FileInfo]::new($msi).Length -or
    $metadata.sha256 -ne (Get-FileHash -LiteralPath $msi -Algorithm SHA256).Hash) {
    throw 'Generated release metadata does not match the installer.'
}
if (-not [System.IO.Directory]::Exists($release)) {
    [System.IO.Directory]::Move($stagedRelease, $release)
} else {
    # An existing empty directory cannot be atomically replaced. Expose the manifest last.
    $destination = [System.IO.DirectoryInfo]::new($release)
    if ($destination.Attributes.HasFlag([System.IO.FileAttributes]::ReparsePoint) -or
        $destination.GetFileSystemInfos().Length -ne 0) { throw 'The release directory is no longer empty.' }
    $moved = [System.Collections.Generic.Stack[string]]::new()
    try {
        foreach ($name in $fileName, 'release.json.sig', 'release.json') {
            [System.IO.File]::Move((Join-Path $stagedRelease $name), (Join-Path $release $name))
            $moved.Push($name)
        }
    } catch {
        while ($moved.Count -gt 0) {
            $name = $moved.Pop()
            [System.IO.File]::Move((Join-Path $release $name), (Join-Path $stagedRelease $name))
        }
        throw
    }
    [System.IO.Directory]::Delete($stagedRelease, $false)
}
Write-Host "Verified MSI      $(Join-Path $release $fileName)"
Write-Host "Release manifest  $(Join-Path $release 'release.json')"
Write-Host "Release signature $(Join-Path $release 'release.json.sig')"
Write-Host "Published files   $publish"
Write-Host "SHA-256           $($metadata.sha256)"
