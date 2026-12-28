#requires -Version 7.4
# Exercise the launcher with a disposable publication and an actual Windows file version.
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
. (Join-Path $root 'tools/LocalDesktop.ps1')
$probe = (Get-Command dotnet.exe -CommandType Application | Select-Object -First 1).Source
$version = (Get-Item -LiteralPath $probe).VersionInfo.FileVersionRaw
$stage = [IO.Directory]::CreateTempSubdirectory('InfiniteGPU-Launcher-').FullName
$script:builds = 0

function Publish-LocalDesktop([string]$Project, [string]$Work, [string]$App) {
    $script:builds++
    if ($script:fail) { throw 'Synthetic publish failure' }
    Copy-Item -LiteralPath $probe -Destination (Join-Path $App 'InfiniteGPU.Desktop.exe') -Force
    [IO.File]::WriteAllText((Join-Path $App 'InfiniteGPU.ClientBridge.dll'), '')
}

function Assert-Preview([int]$Builds, [switch]$Rebuild) {
    $path = Initialize-LocalDesktop $stage $stage -Rebuild:$Rebuild
    if ($script:builds -ne $Builds -or $path -ne "$stage\Apps\Local-$version\InfiniteGPU.Desktop.exe") {
        throw "Unexpected preview after $Builds expected builds."
    }
}

try {
    $project = 'desktop/InfiniteGPU.Desktop/InfiniteGPU.Desktop/InfiniteGPU.Desktop.csproj'
    foreach ($path in @($project, 'desktop/InfiniteGPU.Desktop/InfiniteGPU.Desktop/MainWindow.xaml.cs',
        'desktop/InfiniteGPU.Desktop/InfiniteGPU.Desktop/Constants/Constants.cs',
        'frontend/src/shared/bridgeContract.ts', 'frontend/src/shared/host.ts',
        'frontend/src/shared/services/DesktopBridge.ts', 'shared/InfiniteGPU.ClientBridge/BridgeContract.cs')) {
        $file = Join-Path $stage $path
        [void][IO.Directory]::CreateDirectory((Split-Path -Parent $file))
        [IO.File]::WriteAllText($file, '')
    }
    [IO.File]::WriteAllText((Join-Path $stage $project),
        "<Project><PropertyGroup/><PropertyGroup><FileVersion>$version</FileVersion></PropertyGroup></Project>")
    $legacy = [IO.Directory]::CreateDirectory((Join-Path $stage 'Apps/Local')).FullName
    Copy-Item -LiteralPath $probe -Destination (Join-Path $legacy 'InfiniteGPU.Desktop.exe')
    Assert-Preview 1
    Assert-Preview 1
    [IO.File]::WriteAllText((Join-Path $stage 'frontend/src/shared/bridgeContract.ts'), 'v2')
    Assert-Preview 2
    [IO.File]::WriteAllText((Join-Path $stage 'shared/InfiniteGPU.ClientBridge/BridgeContract.cs'), 'v3')
    Assert-Preview 3
    Assert-Preview 4 -Rebuild
    $script:fail = $true
    try {
        Assert-Preview 5 -Rebuild
        throw 'A failed build was accepted.'
    } catch {
        if ($_.Exception.Message -ne 'Synthetic publish failure') { throw }
    }
    $script:fail = $false
    Assert-Preview 6
    Assert-Preview 6
    [IO.File]::WriteAllText((Join-Path $stage "Apps/Local-$version/InfiniteGPU.Desktop.exe"), '')
    Assert-Preview 7
    Write-Host 'PASS local desktop rebuild, reuse, contract changes, explicit rebuild, failed publish and damaged client.'
} finally {
    $temp = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
    $folder = (Resolve-Path -LiteralPath $stage).Path
    if ((Split-Path -Leaf $folder) -like 'InfiniteGPU-Launcher-*' -and
        (Split-Path -Parent $folder) -eq $temp.TrimEnd('\')) {
        Remove-Item -LiteralPath $folder -Recurse -Force
    }
}
