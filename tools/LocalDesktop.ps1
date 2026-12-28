#requires -Version 7.4
# Vite serves the checked-out bridge contract even when the preview services are already running.
function Get-LocalDesktopContract([string]$Root) {
    $files = @(
        'desktop/InfiniteGPU.Desktop/InfiniteGPU.Desktop/InfiniteGPU.Desktop.csproj'
        'desktop/InfiniteGPU.Desktop/InfiniteGPU.Desktop/MainWindow.xaml.cs'
        'desktop/InfiniteGPU.Desktop/InfiniteGPU.Desktop/Constants/Constants.cs'
        'frontend/src/shared/bridgeContract.ts'
        'frontend/src/shared/host.ts'
        'frontend/src/shared/services/DesktopBridge.ts'
    )
    $paths = @($files | ForEach-Object { Join-Path $Root $_ })
    $paths += (Get-ChildItem -LiteralPath "$Root/shared/InfiniteGPU.ClientBridge" -File -Filter '*.cs' |
        Sort-Object Name).FullName
    return (Get-FileHash -LiteralPath $paths -Algorithm SHA256 -ErrorAction Stop).Hash -join "`n"
}

function Publish-LocalDesktop([string]$Project, [string]$Work, [string]$App) {
    dotnet publish $Project `
        -c Release -r win-x64 --self-contained true --artifacts-path "$Work/Build" -o $App -m:1 `
        --disable-build-servers -p:BuildInParallel=false -p:UseSharedCompilation=false `
        -p:InfiniteGpuLocalPreview=true -p:Platform=x64 -p:PublishProfile=win-x64 -p:PublishReadyToRun=false `
        -p:WindowsPackageType=None -p:WindowsAppSDKSelfContained=true -p:PublishSingleFile=false `
        -p:PublishTrimmed=false -p:EnableLanguageNode=true -p:DebugType=None -p:DebugSymbols=false -p:GenerateAppxPackageOnBuild=false
    if ($LASTEXITCODE) { throw 'Desktop publish failed. Close the local app before rebuilding.' }
}

function Initialize-LocalDesktop([string]$Root, [string]$Stage, [switch]$Rebuild) {
    $project = Join-Path $Root 'desktop/InfiniteGPU.Desktop/InfiniteGPU.Desktop/InfiniteGPU.Desktop.csproj'
    $descriptor = [xml](Get-Content -LiteralPath $project -Raw)
    $version = [version]$descriptor.SelectSingleNode('/Project/PropertyGroup/FileVersion').InnerText
    if (!$version -or $version.Revision -lt 0) { throw 'Expected a four-part desktop FileVersion.' }

    $work = Join-Path $Stage 'Services'
    $app = Join-Path $Stage "Apps/Local-$version"
    $desktop = Join-Path $app 'InfiniteGPU.Desktop.exe'
    $bridge = Join-Path $app 'InfiniteGPU.ClientBridge.dll'
    $stamp = Join-Path $app '.local-contract'
    $contract = Get-LocalDesktopContract $Root
    if (!$Rebuild -and (Test-Path -LiteralPath $desktop -PathType Leaf) -and
        (Get-Item -LiteralPath $desktop).VersionInfo.FileVersionRaw -eq $version -and
        (Test-Path -LiteralPath $bridge -PathType Leaf) -and (Test-Path -LiteralPath $stamp -PathType Leaf) -and
        [IO.File]::ReadAllText($stamp) -ceq $contract) {
        return $desktop
    }

    $apps = [IO.Path]::GetFullPath((Join-Path $Stage 'Apps')) + [IO.Path]::DirectorySeparatorChar
    foreach ($process in Get-Process -Name 'InfiniteGPU.Desktop' -ErrorAction SilentlyContinue) {
        if ($process.Path -and $process.Path.StartsWith($apps, [StringComparison]::OrdinalIgnoreCase)) {
            throw 'Close InfiniteGPU · Local and run .\local.ps1 again to update the preview.'
        }
    }

    [void][IO.Directory]::CreateDirectory($app)
    # Share reads only after publication. An interrupted or failed build leaves an empty stamp.
    $marker = [IO.File]::Open($stamp, 'Create', 'Write', 'None')
    try {
        Write-Host "Building InfiniteGPU · Local $version"
        Publish-LocalDesktop $project $work $app | ForEach-Object { Write-Host $_ }
        if (!(Test-Path -LiteralPath $bridge -PathType Leaf) -or
            (Get-Item -LiteralPath $desktop -ErrorAction Stop).VersionInfo.FileVersionRaw -ne $version -or
            (Get-LocalDesktopContract $Root) -cne $contract) {
            throw 'Desktop build or bridge contract changed. Run .\local.ps1 again.'
        }
        $bytes = [Text.Encoding]::UTF8.GetBytes($contract)
        $marker.Write($bytes, 0, $bytes.Length)
    } finally {
        $marker.Dispose()
    }
    return $desktop
}
