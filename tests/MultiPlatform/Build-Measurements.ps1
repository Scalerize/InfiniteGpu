#Requires -Version 7.2
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $ArtifactsPath,
    [string] $PackageSource,
    [switch] $IncludeDecoderReference
)

# A fresh artifacts tree is required so an incremental build cannot inherit an old measurement binary.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/MeasurementHashes.ps1"
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../..')).Path
$build = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($ArtifactsPath)
if (Test-Path -LiteralPath $build) { throw 'Choose a new artifacts folder.' }
$null = [IO.Directory]::CreateDirectory($build)
$import = Join-Path $PSScriptRoot 'Measure-Inputs.targets'
$options = @('-c','Release','-m:1','--artifacts-path',$build,'--disable-build-servers',
    '-p:UseSharedCompilation=false','-p:BuildInParallel=false',"-p:CustomAfterMicrosoftCommonTargets=$import")
if ($PackageSource) {
    $options += @('--source',(Resolve-Path -LiteralPath $PackageSource).Path,'-p:NuGetAudit=false')
}
if ($IncludeDecoderReference) {
    # Keep the older implementation entirely outside the product. Compile the same files,
    # references and options with exactly one dispatch branch removed in a temporary copy.
    $prior = Join-Path $build 'obj/decoder-reference'
    $null = [IO.Directory]::CreateDirectory($prior)
    $source = Join-Path $root 'compute/InfiniteGPU.Language/Numerics/FrozenMatrix.cs'
    $original = [IO.File]::ReadAllText($source)
    $branch = '        if (DenseVector.TryProject(source, input, bias, transposed, ct, out var output)) return output;'
    if ($original.Split([string[]]@($branch),[StringSplitOptions]::None).Length -ne 2) {
        throw 'Expected exactly one dense projection dispatch.'
    }
    [IO.File]::WriteAllText((Join-Path $prior 'FrozenMatrix.cs'), $original.Replace($branch,''))
    $options += "-p:MeasurementReference=$prior"
}
$projects = 'RuntimeTests','PartitionTests','NativeTests'
$sources = [Collections.Generic.SortedDictionary[string,string]]::new([StringComparer]::Ordinal)
foreach ($file in Get-ChildItem -LiteralPath $PSScriptRoot -Filter '*Measure*' -File) {
    if ($file.Extension -in '.targets','.ps1') {
        $sources[(Get-MeasurementRelativePath $root $file.FullName)] = Get-MeasurementHash $file.FullName
    }
}
foreach ($project in $projects) {
    $path = Join-Path $root "tests/InfiniteGPU.$project/InfiniteGPU.$project.csproj"
    & dotnet build $path @options
    if ($LASTEXITCODE) { throw "Compilation failed for $project." }
}
if ($IncludeDecoderReference) {
    $client = @(Get-ChildItem -LiteralPath "$build/bin/InfiniteGPU.NativeTests" -Recurse -File -Filter 'InfiniteGPU.NativeTests.dll')
    if ($client.Count -ne 1 -or $original -cne [IO.File]::ReadAllText($source)) { throw 'Decoder build changed.' }
    $reference = Join-Path $client[0].DirectoryName 'reference'
    $null = [IO.Directory]::CreateDirectory($reference)
    Copy-Item -LiteralPath (Join-Path $prior 'InfiniteGPU.Language.dll') -Destination $reference
}

$generated = (Join-Path $build 'obj') + [IO.Path]::DirectorySeparatorChar
$packages = (Get-MeasurementPackageRoot).TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
foreach ($manifest in Get-ChildItem -LiteralPath $generated -Recurse -Filter 'measurement-inputs.sha256' -File) {
    foreach ($line in [IO.File]::ReadAllLines($manifest.FullName)) {
        if ($line -notmatch '^([A-F0-9]{64})  (.+)$') { throw 'Malformed build input.' }
        $hash = $Matches[1]
        $path = $Matches[2]
        if ($path.StartsWith($generated, [StringComparison]::Ordinal)) { continue }
        $name = if ($path.StartsWith($packages, [StringComparison]::Ordinal)) {
            # Microsoft.NET.Test.Sdk, for example, contributes its own compiled Program.cs.
            '@packages/' + (Get-MeasurementRelativePath $packages $path)
        } else { Get-MeasurementRelativePath $root $path }
        if ($sources.ContainsKey($name) -and $sources[$name] -ne $hash) { throw "Inconsistent build input $name." }
        $sources[$name] = $hash
    }
}
foreach ($project in $projects) {
    if (!$sources.ContainsKey("tests/InfiniteGPU.$project/InfiniteGPU.$project.csproj")) {
        throw "Missing build inputs for $project."
    }
}
foreach ($file in 'tests/Shared/ProcessIo.cs','compute/InfiniteGPU.Language/Numerics/DenseVector.cs',
    'tests/InfiniteGPU.RuntimeTests/RegionCorpusTests.cs','tests/InfiniteGPU.PartitionTests/TrainingStepOwnershipTests.cs',
    'tests/InfiniteGPU.NativeTests/MixedPrecisionChecks.DenseVector.cs') {
    if (!$sources.ContainsKey($file)) { throw "Missing build input $file." }
}
$sources.GetEnumerator() | ForEach-Object { '{0}  {1}' -f $_.Value,$_.Key } |
    Set-Content -LiteralPath (Join-Path $build 'sources.sha256') -Encoding utf8NoBOM

# Fingerprint managed dependencies, runtime configuration and native engines in the three test output trees.
$files = foreach ($project in $projects) {
    $directory = Join-Path $build "bin/InfiniteGPU.$project"
    if (@(Get-ChildItem -LiteralPath $directory -Recurse -File -Filter "InfiniteGPU.$project.dll").Count -ne 1) {
        throw "Expected one test binary for $project."
    }
    Get-ChildItem -LiteralPath $directory -Recurse -File |
        Where-Object { $_.Extension -in '.dll','.exe','.json','.so','.dylib' }
}
$files | Sort-Object FullName | ForEach-Object {
    '{0}  {1}' -f (Get-MeasurementHash $_.FullName),(Get-MeasurementRelativePath $build $_.FullName)
} | Set-Content -LiteralPath (Join-Path $build 'binaries.sha256') -Encoding utf8NoBOM
Confirm-MeasurementBuild $root $build
Write-Output "Verified $($sources.Count) source inputs and $($files.Count) binary files."
