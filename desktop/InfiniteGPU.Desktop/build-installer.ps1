#requires -Version 7.4
<#
.SYNOPSIS
    Publish the self-contained Windows x64 desktop and its workers, then verify the Velopack package.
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
    [string]$SignParams,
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

function Assert-InfiniteFile([string]$Directory, [string]$Name) {
    $path = Join-Path $Directory $Name
    if (-not [System.IO.File]::Exists($path) -or [System.IO.FileInfo]::new($path).Length -eq 0) {
        throw "Missing or empty published file $path."
    }
}

if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT -or -not [Environment]::Is64BitOperatingSystem) {
    throw 'Windows x64 is required to build the Velopack package.'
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

foreach ($hostPath in 'InfiniteGPU.Desktop', 'InfiniteGPU.Inference.Worker', 'InfiniteGPU.JavaScript.Worker',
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
    'Acornima.dll', 'Jint.dll', 'InfiniteGPU.Tools.dll',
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

$tools = Join-Path $repo 'artifacts\vpk'
$vpk = Join-Path $tools 'vpk.exe'
if (!(Test-Path $vpk)) {
    Invoke-InfiniteDotNet @('tool','install','vpk','--version','1.2.161','--tool-path',$tools)
}
if (!((& $vpk -H) -match 'Velopack CLI 1\.2\.161\b')) { throw 'Expected vpk 1.2.161' }
$semver = ([version]$version).ToString(3)
$pack = @('pack','--packId','InfiniteGPU.Windows','--packTitle','InfiniteGpu','--packAuthors','Scalerize',
    '--runtime','win-x64','--packVersion',$semver,'--mainExe','InfiniteGPU.Desktop.exe','--packDir',$publish,
    '--outputDir',$stagedRelease,'--icon',(Join-Path $publish 'Assets\logo-blue.ico'),
    '--noDefaultExclude','--noPortable','--framework','webview2','--delta','None')
if ($SignParams) { $pack += @('--signParams',$SignParams,'--signExclude','^(?!.*(Setup|Update)\.exe$).*') }
& $vpk @pack
if ($LASTEXITCODE) { throw 'Velopack packaging failed.' }
$setup = Get-Item "$stagedRelease\*Setup.exe"
Rename-Item -LiteralPath $setup.FullName -NewName "InfiniteGPU.Desktop-$version-x64.exe"
$package = Get-Item "$stagedRelease\InfiniteGPU.Windows-$semver-full.nupkg"
Invoke-InfiniteDotNet @($builder, 'verify-velopack', '--source', $publish, '--package', $package.FullName)
@{
    version = $version
    fileName = $package.Name
    size = $package.Length
    sha256 = (Get-FileHash $package.FullName).Hash.ToLowerInvariant()
} | ConvertTo-Json -Compress | Set-Content "$stagedRelease\windows.json" -Encoding utf8NoBOM
& $signer -Operation Sign -Directory $stagedRelease
& $signer -Operation Verify -Directory $stagedRelease
if ([IO.Directory]::Exists($release)) {
    if ([IO.File]::GetAttributes($release).HasFlag([IO.FileAttributes]::ReparsePoint)) {
        throw 'Expected a physical output directory.'
    }
    [IO.Directory]::Delete($release, $false)
}
[IO.Directory]::Move($stagedRelease, $release)
Write-Host "Verified Windows release $release"
