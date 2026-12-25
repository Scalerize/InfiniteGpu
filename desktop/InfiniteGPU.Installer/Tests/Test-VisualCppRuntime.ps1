#requires -Version 7.4
<#
.SYNOPSIS
    Check small x64 MSIs in restricted Windows Installer sessions that cannot change the system.
#>
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Archive)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
if (-not $IsWindows -or [Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture -ne 'X64') {
    throw 'Use an x64 PowerShell process on Windows.'
}
$archiveFile = (Get-Item -LiteralPath $Archive -ErrorAction Stop).FullName
$installer = Split-Path -Parent $PSScriptRoot
$assets = Join-Path (Split-Path -Parent $installer) 'InfiniteGPU.Desktop\InfiniteGPU.Desktop\Assets'
$dotnet = (Get-Command dotnet.exe -CommandType Application | Select-Object -First 1).Source
$temporary = [IO.Directory]::CreateTempSubdirectory('InfiniteGPU-VC-Test-')
$testRoot = $temporary.FullName

function Invoke-VisualCppFixture([string[]]$Arguments, [string]$ExpectedFailure) {
    $outcome = & $dotnet @Arguments 2>&1
    if ($ExpectedFailure) {
        if ($LASTEXITCODE -eq 0 -or ($outcome -join ' ') -notmatch $ExpectedFailure) {
            throw "Expected failure matching '$ExpectedFailure'. Received $outcome"
        }
    } elseif ($LASTEXITCODE -ne 0) { throw "Fixture command failed. $outcome" }
}

function Read-VisualCppColumn([object]$Database, [string]$Sql) {
    $view = $Database.OpenView($Sql)
    try {
        [void]$view.Execute()
        while ($null -ne ($row = $view.Fetch())) {
            try { $row.StringData(1) }
            finally { [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($row) }
        }
    } finally {
        [void]$view.Close()
        [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($view)
    }
}

function Assert-VisualCppConditions([string]$Path, [bool]$AppLocal) {
    $engine = New-Object -ComObject WindowsInstaller.Installer
    try {
        $db = $engine.OpenDatabase($Path, 0)
        try {
            $tables = @(Read-VisualCppColumn $db 'SELECT * FROM _Tables')
            $checks = @(Read-VisualCppColumn $db 'SELECT * FROM LaunchCondition')
            $properties = @(Read-VisualCppColumn $db 'SELECT * FROM AppSearch')
            $runtime = @($properties | Where-Object { $_ -match '^IG_(MSVCP|VCRUNTIME)' })
            # AppSearch always reads Signature, including when every lookup uses RegLocator.
            if (-not $tables.Contains('Signature')) { throw 'AppSearch requires a Signature table (MSI 2228).' }
            $files = @(Read-VisualCppColumn $db 'SELECT * FROM Signature')
            $expected = if ($AppLocal) { 0 } else { 4 }
            if ($tables.Contains('DrLocator') -eq $AppLocal -or $files.Count -ne $expected -or
                $runtime.Count -ne $expected -or
                [bool]($checks -match 'IG_VCRUNTIME140') -eq $AppLocal -or
                -not ($checks -match 'IG_WEBVIEW_MACHINE.*IG_WEBVIEW_USER') -or
                -not ($checks -match 'VersionNT64') -or -not ($checks -match 'RollbackDisabled')) {
                throw 'The VC++ version boundary or other Windows installation requirements changed.'
            }
        } finally { [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($db) }

        # Option 1 opens a restricted session. Only search and evaluate in-memory properties.
        $session = $engine.OpenPackage($Path, 1)
        try {
            $status = $session.DoAction('AppSearch')
            if ($status -ne 1) { throw "Windows Installer AppSearch failed. Status $status." }
            foreach ($name in 'IG_MSVCP140','IG_MSVCP140_1','IG_VCRUNTIME140','IG_VCRUNTIME140_1',
                'IG_WEBVIEW_MACHINE','IG_WEBVIEW_USER') {
                [void]$session.GetType().InvokeMember('Property', 'SetProperty', $null, $session, @($name, ''))
            }
            $webView = $checks -match 'IG_WEBVIEW_MACHINE'
            if ($webView.Count -ne 1 -or $session.EvaluateCondition($webView[0]) -ne 0) {
                throw 'WebView2 must remain a prerequisite.'
            }
            [void]$session.GetType().InvokeMember('Property', 'SetProperty', $null, $session,
                @('IG_WEBVIEW_USER', '123.0.1.0'))
            $rejected = @(foreach ($check in $checks) {
                if ($session.EvaluateCondition([string]$check) -ne 1) { $check }
            })
            if ($AppLocal -and $rejected.Count -ne 0 -or
                -not $AppLocal -and ($rejected.Count -ne 1 -or $rejected[0] -notmatch 'IG_VCRUNTIME140')) {
                throw "Incorrect launch conditions with WebView2 present and VC++ absent. Local=$AppLocal $($rejected.Count) failures. $rejected"
            }
        } finally { [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($session) }
    } finally { [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($engine) }
}

try {
    $previous = @()
    foreach ($version in '1.1.1.0', '1.1.2.0', '1.1.3.0', '1.2.6.0') {
        $local = [version]$version -ge [version]'1.1.2.0'
        $directory = Join-Path $testRoot $version
        $build = Join-Path $directory 'artifacts'
        $publish = Join-Path $directory 'Publication privée'
        $output = Join-Path $directory 'release'
        $msi = Join-Path $output "InfiniteGPU.Desktop-$version-x64.msi"
        $project = Join-Path $installer 'InfiniteGPU.Installer.csproj'
        Invoke-VisualCppFixture @('build', $project, '-c', 'Release', '-m:1', '--artifacts-path', $build,
            '-p:NuGetAudit=false', "-p:FileVersion=$version", '-v:q')
        $builder = Join-Path $build 'bin\InfiniteGPU.Installer\release\InfiniteGPU.Installer.dll'
        foreach ($child in 'Assets','Training','Language','ThirdPartyNotices') {
            [void][IO.Directory]::CreateDirectory((Join-Path $publish $child))
        }
        [IO.File]::Copy([IO.Path]::ChangeExtension($builder, '.exe'), (Join-Path $publish 'InfiniteGPU.Desktop.exe'))
        [IO.File]::Copy((Join-Path $assets 'logo-blue.ico'), (Join-Path $publish 'Assets\logo-blue.ico'))
        [IO.File]::WriteAllText((Join-Path $publish 'Assets\ErrorPage.html'), 'test')
        $make = @($builder, 'build', '--source', $publish, '--output', $output) + $previous
        $verify = @($builder, 'verify', '--source', $publish, '--package', $msi) + $previous
        if ($local) {
            Invoke-VisualCppFixture $make 'Missing or altered Microsoft Visual C\+\+ runtime'
            $stage = @($builder, 'vc-runtime', '--source', $publish, '--archive')
            $fake = Join-Path $directory 'substitute.vsix'
            [IO.File]::WriteAllText($fake, 'test')
            Invoke-VisualCppFixture ($stage + $fake) 'differs from the pinned Microsoft catalog'
            Invoke-VisualCppFixture ($stage + $archiveFile)
            Invoke-VisualCppFixture ($stage + $archiveFile) 'unused app-local destination'
            $files = @(Get-ChildItem -LiteralPath $publish -Recurse -Filter '*.dll' -File)
            if ($files.Count -ne 11) { throw 'Unexpected app-local file count.' }
            foreach ($file in $files) {
                if ($file.Name -notin 'msvcp140.dll','msvcp140_1.dll','vcruntime140.dll','vcruntime140_1.dll' -or
                    ($file.Name -eq 'msvcp140_1.dll' -and $file.Directory.Name -eq 'Language')) {
                    throw 'Unexpected runtime file or location.'
                }
            }
        }
        Invoke-VisualCppFixture $make
        Invoke-VisualCppFixture $verify
        Assert-VisualCppConditions $msi $local
        if ($version -eq '1.2.6.0') {
            $legacy = [IO.Directory]::CreateDirectory((Join-Path $publish 'Pipelines'))
            [IO.File]::WriteAllText((Join-Path $legacy.FullName 'stale.txt'), 'legacy')
            Invoke-VisualCppFixture $verify 'legacy pipeline runtime'
        }
        if ($version -eq '1.1.2.0') {
            $another = @($builder, 'build', '--source', $publish, '--output', (Join-Path $directory 'rejected'))
            foreach ($name in 'msvcp140.dll','Training\msvcp140_1.dll','Language\vcruntime140.dll',
                'ThirdPartyNotices\Microsoft-Visual-Cpp.txt') {
                $path = Join-Path $publish $name
                $bytes = [IO.File]::ReadAllBytes($path)
                $bytes[-1] = $bytes[-1] -bxor 1
                [IO.File]::WriteAllBytes($path, $bytes)
                Invoke-VisualCppFixture $another 'Missing or altered Microsoft Visual C\+\+'
                Invoke-VisualCppFixture $verify 'Missing or altered Microsoft Visual C\+\+'
                $bytes[-1] = $bytes[-1] -bxor 1
                [IO.File]::WriteAllBytes($path, $bytes)
            }
            $debug = Join-Path $publish 'Language\vcruntime140d.dll'
            [IO.File]::Copy((Join-Path $publish 'vcruntime140.dll'), $debug)
            Invoke-VisualCppFixture $another 'Unexpected Visual C\+\+ component'
            [IO.File]::Delete($debug)
            Invoke-VisualCppFixture $verify
        }
        Write-Host "Verified MSI $version and its runtime requirements."
        $previous = @('--previous', $msi)
    }
} finally {
    $temporary.Refresh()
    $parent = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath([IO.Path]::GetTempPath()))
    if ($temporary.Parent.FullName -ne $parent -or -not $temporary.Name.StartsWith('InfiniteGPU-VC-Test-') -or
        $temporary.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint) -or
        (Resolve-Path -LiteralPath $testRoot).ProviderPath -ne $temporary.FullName) {
        throw 'Unexpected disposable workspace. Cleanup cancelled.'
    }
    [IO.Directory]::Delete($temporary.FullName, $true)
}
