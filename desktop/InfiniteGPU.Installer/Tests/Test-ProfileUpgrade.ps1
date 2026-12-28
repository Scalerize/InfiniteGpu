#requires -Version 7.4
# Test the Windows upgrade without starting WinUI, WebView2 or a real user session.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$desktop = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\..\InfiniteGPU.Desktop\InfiniteGPU.Desktop')).Path
$legacy = 'Scalerize.InfiniteGpu.Desktop'
$current = 'InfiniteGPU.Desktop'
$preview = 'InfiniteGPU.Desktop.LocalPreview'

function New-ProfileProbe([string]$variant) {
    # Windows resolves the known folder independently of $env:LOCALAPPDATA.
    # Compile the unmodified sources against a test-only System.Environment.
    $shim = Join-Path $work.FullName "$variant.cs"
    [IO.File]::WriteAllText($shim, @'
namespace System
{
    internal static class Environment
    {
        public static string? Root = null;
        public enum SpecialFolder { LocalApplicationData }
        public static string GetFolderPath(SpecialFolder folder) =>
            Root ?? throw new InvalidOperationException("Missing synthetic profile root.");
    }
}
namespace InfiniteGPU.Desktop.Services
{
    public interface IProviderIdentity
    {
        System.Threading.Tasks.Task<string> GetOrCreateIdentifierAsync(System.Threading.CancellationToken cancellationToken);
    }
}
'@)
    $sources = @(
        $shim
        (Join-Path $desktop 'Constants\Constants.cs')
        (Join-Path $desktop 'Services\DeviceIdentifierService.cs')
    )
    $dll = Join-Path $work.FullName "$variant.dll"
    # CS0436 is the intentional override of System.Environment in this assembly only.
    $options = @('/nullable:enable', '/nowarn:0436')
    if ($variant -eq 'Preview') { $options += '/define:INFINITEGPU_LOCAL_PREVIEW' }
    Add-Type -Path $sources -CompilerOptions $options -OutputAssembly $dll
    return $dll
}

function Test-ProfileCase([string]$name, [string[]]$existing, [string]$expected, [string]$probe) {
    $root = $work.CreateSubdirectory($name).FullName
    $ids = @{}
    foreach ($profile in $existing) {
        $directory = [IO.Directory]::CreateDirectory((Join-Path $root "$profile\Device"))
        $ids[$profile] = [guid]::NewGuid().ToString('D')
        [IO.File]::WriteAllText((Join-Path $directory.FullName 'device-id.txt'), $ids[$profile])
    }

    foreach ($launch in 1, 2) {
        # A fresh load resets the static profile selection and the instance's ID cache.
        $assembly = [Reflection.Assembly]::Load([IO.File]::ReadAllBytes($probe))
        $assembly.GetType('System.Environment', $true).GetField('Root').SetValue($null, $root)
        $constants = $assembly.GetType('InfiniteGPU.Desktop.Constants.Constants', $true)
        $actual = $constants.GetField('ProfileDirectory').GetValue($null)
        if ($actual -cne $expected) { throw "$name launch $launch selected $actual instead of $expected." }
        $key = $constants.GetField('SingleInstanceKey', 'NonPublic,Static').GetRawConstantValue()
        $expectedKey = if ($expected -eq $preview) { "$preview.Main" } else { "$legacy.Main" }
        if ($key -cne $expectedKey) { throw "$name changed the instance key." }
        if ($expected -eq $preview -and
            $constants.GetField('PreviewRoot', 'NonPublic,Static').GetValue($null) -cne (Join-Path $root $preview)) {
            throw "$name escaped the preview directory."
        }

        $service = [Activator]::CreateInstance($assembly.GetType('InfiniteGPU.Desktop.Services.DeviceIdentifierService', $true))
        $id = $service.GetOrCreateIdentifierAsync([Threading.CancellationToken]::None).GetAwaiter().GetResult()
        if (-not $ids.ContainsKey($expected)) {
            if ([guid]::ParseExact($id, 'D') -eq [guid]::Empty -or $ids.ContainsValue($id)) {
                throw "$name did not generate an independent ID."
            }
            $ids[$expected] = $id
        }
        if ($id -cne $ids[$expected]) { throw "$name launch $launch changed the device ID." }
        if ([IO.Directory]::GetDirectories($root).Length -ne $ids.Count) { throw "$name created an unexpected profile." }
        foreach ($profile in $ids.Keys) {
            $path = Join-Path $root "$profile\Device\device-id.txt"
            if ([IO.File]::ReadAllText($path) -cne $ids[$profile]) { throw "$name changed the ID stored in $profile." }
        }
    }
    Write-Host "PASS $name (two launches)"
}

$work = [IO.Directory]::CreateTempSubdirectory('InfiniteGPU-UpgradeTests-')
try {
    $releaseProbe = New-ProfileProbe 'Release'
    $previewProbe = New-ProfileProbe 'Preview'
    Test-ProfileCase 'LegacyOnly' @($legacy) $legacy $releaseProbe
    Test-ProfileCase 'CurrentOnly' @($current) $current $releaseProbe
    Test-ProfileCase 'Both' @($legacy, $current) $legacy $releaseProbe
    Test-ProfileCase 'CleanInstall' @() $current $releaseProbe
    Test-ProfileCase 'Preview' @($legacy, $current) $preview $previewProbe
} finally {
    if ($work.Parent.FullName -eq [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetTempPath()) -and
        $work.Name.StartsWith('InfiniteGPU-UpgradeTests-', [StringComparison]::Ordinal)) {
        $work.Delete($true)
    }
}
