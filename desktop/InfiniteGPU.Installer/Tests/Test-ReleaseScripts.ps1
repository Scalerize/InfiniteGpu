#requires -Version 7.4
# Exercise version changes on tiny, isolated copies. Never invoke the signer or publish the desktop.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$repository = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\..\..')).Path
$work = [System.IO.Directory]::CreateTempSubdirectory('InfiniteGPU-VersionTests-')
try {
    $fixture = Join-Path $work.FullName 'Répertoire de test 東京'
    $frontend = Join-Path $fixture 'frontend'
    $landing = Join-Path $fixture 'landing\index.html'
    $campaigns = 'providers', 'requesters' | ForEach-Object { Join-Path $fixture "landing\$_.html" }
    $desktop = Join-Path $fixture 'desktop\InfiniteGPU.Desktop\InfiniteGPU.Desktop'
    [System.IO.Directory]::CreateDirectory($frontend) | Out-Null
    [System.IO.Directory]::CreateDirectory((Split-Path -Parent $landing)) | Out-Null
    [System.IO.Directory]::CreateDirectory($desktop) | Out-Null
    $csproj = Join-Path $desktop 'InfiniteGPU.Desktop.csproj'
    $package = Join-Path $frontend 'package.json'
    $lock = Join-Path $frontend 'package-lock.json'
    $versionScript = Join-Path $fixture 'update-version.ps1'
    $buildScript = Join-Path (Split-Path -Parent $desktop) 'build-installer.ps1'
    Copy-Item -LiteralPath (Join-Path $repository 'update-version.ps1') -Destination $versionScript
    Copy-Item -LiteralPath (Join-Path $repository 'desktop\InfiniteGPU.Desktop\build-installer.ps1') -Destination $buildScript
    $xml = '<Project><PropertyGroup><Version>1.0.16.0</Version><FileVersion>1.0.16.0</FileVersion><AssemblyVersion>1.0.16.0</AssemblyVersion></PropertyGroup></Project>'
    $original = '{"name":"example","version":"1.0.16","requiredDesktopVersion":"1.0.16.0","note":"café 東京"}'
    $lockJson = '{"version":"1.0.16","packages":{"":{"name":"example","version":"1.0.16"},"node_modules/demo":{"version":"1.0.16"}}}'
    $html = '<a href="/releases/stable/InfiniteGPU.Desktop-1.0.16.0-x64.msi">Download</a> <p>東京 1.0.16.0</p><span itemprop="softwareVersion">1.0.16.0</span>'
    [System.IO.File]::WriteAllText($csproj, $xml)
    [System.IO.File]::WriteAllText($package, $original, [System.Text.UTF8Encoding]::new($true))
    [System.IO.File]::WriteAllText($lock, $lockJson)
    [System.IO.File]::WriteAllText($landing, $html)
    $campaignLink = '<a href="/releases/stable/InfiniteGPU.Desktop-1.0.16.0-x64.msi">Download for Windows</a>'
    foreach ($page in $campaigns) { [System.IO.File]::WriteAllText($page, $campaignLink) }
    & $versionScript 1.1.0 -WhatIf
    if ((& $versionScript -Check) -ne '1.0.16.0') { throw 'WhatIf modified a version.' }

    # Refuse the landing page and verify that all three successful replacements were rolled back.
    [System.IO.File]::SetAttributes($landing, [System.IO.FileAttributes]::ReadOnly)
    try {
        try {
            & $versionScript 1.1.0
            throw 'An update bypassed the read-only fixture.'
        } catch {
            if ($_.Exception.Message -like 'An update bypassed*') { throw }
        }
    } finally { [System.IO.File]::SetAttributes($landing, [System.IO.FileAttributes]::Normal) }
    if ((& $versionScript -Check) -ne '1.0.16.0') { throw 'Version changes were partially applied.' }
    & $versionScript 1.1.0 | Out-Null
    if ((& $versionScript -Check) -ne '1.1.0.0') { throw 'Metadata is out of sync.' }
    $current = $html.Replace('Desktop-1.0.16.0-x64', 'Desktop-1.1.0.0-x64').Replace('>1.0.16.0</span>', '>1.1.0.0</span>')
    if ([System.IO.File]::ReadAllText($landing) -cne $current) { throw 'Unexpected landing change.' }
    $currentLink = $campaignLink.Replace('1.0.16.0', '1.1.0.0')
    foreach ($page in $campaigns) {
        if ([System.IO.File]::ReadAllText($page) -cne $currentLink) { throw "Unexpected change in $page." }
        foreach ($broken in $campaignLink, ($currentLink + $currentLink), "<!-- $currentLink -->") {
            [System.IO.File]::WriteAllText($page, $broken)
            try {
                & $versionScript -Check | Out-Null
                throw "Accepted an invalid download link in $page."
            } catch {
                if ($_.Exception.Message -like 'Accepted an invalid*') { throw }
            }
        }
        [System.IO.File]::WriteAllText($page, $currentLink)
    }
    foreach ($broken in @(
        $html,
        '<a href="/ScalerizeInfiniteGpuDesktopSetup.msi">Outdated</a>',
        ($current + $current),
        ($current + '<a href="/old.msi">Duplicate</a>'),
        ("<!-- $current -->"),
        ("<template>$current</template>"),
        ("<script>$current</script>"),
        $current.Replace('href=', 'data-href='),
        $current.Replace('/stable/', '/preview/'),
        $current.Replace('softwareVersion', 'unrelated'),
        $current.Replace('>1.1.0.0</span>', '>1.0.16.0</span>'),
        '<p>Missing download link</p>'
    )) {
        [System.IO.File]::WriteAllText($landing, $broken)
        try {
            & $versionScript -Check | Out-Null
            throw 'Accepted an invalid landing link.'
        } catch {
            if ($_.Exception.Message -like 'Accepted an invalid*') { throw }
        }
    }
    [System.IO.File]::WriteAllText($landing, $current)
    if ([System.IO.File]::ReadAllText($package) -cne $original.Replace('1.0.16','1.1.0') -or
        [System.IO.File]::ReadAllBytes($package)[0] -ne 239) { throw 'Encoding or metadata changed.' }
    $updated = [System.IO.File]::ReadAllText($lock) | ConvertFrom-Json -AsHashtable
    if ($updated.packages['node_modules/demo'].version -ne '1.0.16' -or
        $updated.packages[''].version -ne '1.1.0' -or $updated.version -ne '1.1.0') {
        throw 'Unexpected lockfile version change.'
    }
    foreach ($invalid in '1.1.0.1','1.0.16.0','256.0.0.0') {
        try {
            & $versionScript -Version $invalid -WhatIf
            throw "Accepted an invalid version $invalid."
        } catch {
            if ($_.Exception.Message -like 'Accepted an invalid*') { throw }
        }
    }
    $output = Join-Path $fixture 'untouched'
    & $buildScript -OutputDirectory $output -WhatIf
    if (Test-Path -LiteralPath $output) { throw 'WhatIf wrote a release.' }
    Write-Host 'Passed release version, stable download URL, lockfile, rollback, Unicode and dry-run checks.'
} finally {
    # Only the randomly generated test directory is owned by this invocation.
    if ($work.Parent.FullName -eq [System.IO.Path]::TrimEndingDirectorySeparator([System.IO.Path]::GetTempPath()) -and
        $work.Name.StartsWith('InfiniteGPU-VersionTests-', [System.StringComparison]::Ordinal)) {
        $work.Delete($true)
    }
}
