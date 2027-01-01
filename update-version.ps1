<#
.SYNOPSIS
    Check or update the shared desktop and frontend release version.
.EXAMPLE
    .\update-version.ps1 -Check
.EXAMPLE
    .\update-version.ps1 -Version 1.1.1.0 -WhatIf
#>
[CmdletBinding(SupportsShouldProcess, DefaultParameterSetName = 'Update')]
param(
    [Parameter(Mandatory, Position = 0, ParameterSetName = 'Update')]
    [ValidatePattern('^(0|[1-9][0-9]*)(\.(0|[1-9][0-9]*)){2,3}$')]
    [string]$Version,

    [Parameter(Mandatory, ParameterSetName = 'Check')]
    [switch]$Check
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Read-InfiniteReleaseText([string]$RelativePath) {
    $path = Join-Path $PSScriptRoot $RelativePath
    $bytes = [System.IO.File]::ReadAllBytes($path)
    $hasBom = $bytes.Length -ge 3 -and $bytes[0] -eq 239 -and $bytes[1] -eq 187 -and $bytes[2] -eq 191
    $encoding = [System.Text.UTF8Encoding]::new($hasBom, $true)
    $text = $encoding.GetString($bytes).TrimStart([char]0xFEFF)
    $id = [guid]::NewGuid().ToString('N')
    [pscustomobject]@{
        Path = $path
        Bytes = $bytes
        Original = $text
        Text = $text
        Encoding = $encoding
        Pending = "$path.$id.pending"
        Backup = "$path.$id.previous"
    }
}

function Set-InfiniteReleaseField($Document, [string]$Pattern, [string]$NewVersion) {
    $found = [regex]::Matches($Document.Text, $Pattern)
    if ($found.Count -ne 1) { throw "Expected one version field in $($Document.Path). Found $($found.Count)." }
    $field = $found[0].Groups['value']
    $Document.Text = $Document.Text.Remove($field.Index, $field.Length).Insert($field.Index, $NewVersion)
}

$desktop = Read-InfiniteReleaseText 'desktop\InfiniteGPU.Desktop\InfiniteGPU.Desktop\InfiniteGPU.Desktop.csproj'
$frontend = Read-InfiniteReleaseText 'frontend\package.json'
$lock = Read-InfiniteReleaseText 'frontend\package-lock.json'
$site = '..\InfiniteGPU.Site\landing'
if (Test-Path -LiteralPath (Join-Path $PSScriptRoot 'landing')) { $site = 'landing' }
$pages = @()
if (Test-Path -LiteralPath (Join-Path $PSScriptRoot $site)) {
    $landing = Read-InfiniteReleaseText "$site\index.html"
    $pages += $landing
    $pages += Read-InfiniteReleaseText "$site\providers.html"
    $pages += Read-InfiniteReleaseText "$site\requesters.html"
    foreach ($file in Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot "$site\hardware") -Filter '*.html' -File -ErrorAction SilentlyContinue) {
        if (Select-String -LiteralPath $file.FullName -SimpleMatch '/releases/stable/InfiniteGPU.Desktop-' -Quiet) {
            $pages += Read-InfiniteReleaseText "$site\hardware\$($file.Name)"
        }
    }
    $guide = "$site\blog\earn-money-with-your-pc.html"
    if (Test-Path -LiteralPath (Join-Path $PSScriptRoot $guide)) {
        $pages += Read-InfiniteReleaseText $guide
    }
    $alternatives = Join-Path $PSScriptRoot "$site\alternatives"
    if (Test-Path -LiteralPath $alternatives) {
        foreach ($file in Get-ChildItem -LiteralPath $alternatives -Filter '*.html' -File) {
            $pages += Read-InfiniteReleaseText "$site\alternatives\$($file.Name)"
        }
    }
}
$documents = @($desktop, $frontend, $lock) + $pages
$current = [version]([xml]$desktop.Text).SelectSingleNode('/Project/PropertyGroup/FileVersion').InnerText
if ($Check) {
    $target = $current
} else {
    $target = [version]$Version
    if ($target.Revision -lt 0) { $target = [version]"$Version.0" }
}
if ($target.Revision -lt 0 -or $target.Major -gt 255 -or $target.Minor -gt 255 -or
    $target.Build -gt 65534 -or $target.Revision -gt 65534) {
    throw 'Version exceeds the Windows Installer or .NET assembly version limits.'
}
$npm = $target.ToString(3)
$full = $target.ToString(4)
if ($target -ne $current -and [version]$npm -le [version]$current.ToString(3)) {
    throw "A new EXE must advance the first three version fields beyond $current."
}

foreach ($tag in 'Version', 'AssemblyVersion', 'FileVersion') {
    Set-InfiniteReleaseField $desktop "<$tag>(?<value>[0-9.]+)</$tag>" $full
}
# Restrict substitutions to the root records. Nested dependency versions remain byte-for-byte unchanged.
$root = '\A\s*\{[^{}]*?'
$npmField = '"version"\s*:\s*"(?<value>[0-9.]+)"'
Set-InfiniteReleaseField $frontend ($root + $npmField) $npm
Set-InfiniteReleaseField $frontend ($root + '"requiredDesktopVersion"\s*:\s*"(?<value>[0-9.]+)"') $full
Set-InfiniteReleaseField $lock ($root + $npmField) $npm
Set-InfiniteReleaseField $lock ($root + '"packages"\s*:\s*\{\s*""\s*:\s*\{[^{}]*?' + $npmField) $npm
$downloadField = '\shref="/releases/stable/InfiniteGPU\.Desktop-(?<value>[0-9]+(?:\.[0-9]+){3})-x64\.exe"'
$schemaField = '<span itemprop="softwareVersion">(?<value>[0-9]+(?:\.[0-9]+){3})</span>'
foreach ($page in $pages) {
    # A commented-out button, a data-href or a string inside a script cannot serve as the public link.
    $markup = [regex]::Replace($page.Text, '(?is)<!--.*?-->|<(script|style|template)\b[^>]*>.*?</\1\s*>', '')
    $exeLinks = [regex]::Matches($markup, '(?i)<a(?=\s)[^<>]*?\shref\s*=\s*["''][^"''<>]*\.exe["''?#]')
    if ($exeLinks.Count -ne 1 -or $exeLinks[0].Value -cnotmatch $downloadField) {
        throw "Expected one active Windows EXE download link in $($page.Path)."
    }
    Set-InfiniteReleaseField $page $downloadField $full
    if ($page.Path -eq $landing.Path) {
        if ([regex]::Matches($markup, $schemaField).Count -ne 1) {
            throw 'Expected one active softwareVersion in landing/index.html.'
        }
        Set-InfiniteReleaseField $page $schemaField $full
    }
}
$changed = @($documents | Where-Object { $_.Original -cne $_.Text })
if ($Check) {
    if ($changed.Count -gt 0) { throw "Release versions disagree. Check $($changed.Path -join ', ')." }
    return $full
}
if ($changed.Count -eq 0) { return $full }
if (-not $PSCmdlet.ShouldProcess(($changed.Path -join ', '), "Set desktop $full and npm $npm")) { return }

$written = [System.Collections.Generic.Stack[object]]::new()
try {
    foreach ($document in $changed) {
        [System.IO.File]::WriteAllText($document.Pending, $document.Text, $document.Encoding)
    }
    foreach ($document in $changed) {
        $currentBytes = [System.IO.File]::ReadAllBytes($document.Path)
        if ([Convert]::ToBase64String($currentBytes) -cne [Convert]::ToBase64String($document.Bytes)) {
            throw "Concurrent change in $($document.Path). The version update has been cancelled."
        }
        [System.IO.File]::Replace($document.Pending, $document.Path, $document.Backup)
        $written.Push($document)
    }
} catch {
    while ($written.Count -gt 0) {
        $document = $written.Pop()
        [System.IO.File]::Replace($document.Backup, $document.Path, $document.Pending)
    }
    throw
} finally {
    foreach ($document in $changed) {
        if ([System.IO.File]::Exists($document.Pending)) { [System.IO.File]::Delete($document.Pending) }
    }
}
foreach ($document in $changed) { [System.IO.File]::Delete($document.Backup) }
return $full
