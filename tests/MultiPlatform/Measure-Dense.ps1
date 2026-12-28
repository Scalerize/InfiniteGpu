#Requires -Version 7.2
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $ArtifactsPath,
    [Parameter(Mandatory)] [string] $ModelDirectory,
    [Parameter(Mandatory)] [string] $OutputDirectory,
    [ValidateRange(101, 10001)] [int] $Passes = 101,
    [switch] $Request
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/MeasurementHashes.ps1"
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../..')).Path
$build = (Resolve-Path -LiteralPath $ArtifactsPath).Path
$directory = (Resolve-Path -LiteralPath $ModelDirectory).Path
$destination = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
if (Test-Path -LiteralPath $destination) { throw 'Choose a new report directory.' }
$null = [IO.Directory]::CreateDirectory($destination)
Confirm-MeasurementBuild $root $build
$weights = Join-Path $directory 'model.safetensors'
$sha256 = '80521B40281D6CE74E35C9282C22539E75AA0AC8578892B2A59955EF78D55DA1'
if ((Get-MeasurementHash $weights) -ne $sha256 -or
    @(Get-ChildItem -LiteralPath $directory -File -Filter '*.safetensors').Count -ne 1) {
    throw 'Expected the single SmolLM2-135M checkpoint from Mesures.md.'
}
$checks = @{ 'model.safetensors' = $sha256 }
if ($Request) {
    if ($Passes -gt 1001) { throw 'At most 1001 requests per variant.' }
    $checks += @{
        'config.json' = '1D556EAB73B69C7F11F64C557A2F9C6F440BD4C6B89BB2584A6B498C92603843'
        'tokenizer.json' = '9CA9ACDDB6525A194EC8AC7A87F24FBBA7232A9A15FFA1AF0C1224FCD888E47C'
        'tokenizer_config.json' = '4BB9AF56A342753D39374F4016A16574CAB299FE088E896F425CE3C433F61424'
        'merges.txt' = '0B54E8AA4E53D5383E2E4BC635A56B43F9647F7B13832D5D9ECD8F82DAC4F510'
        'vocab.json' = '82B84012E3ADD4D01D12BA14442026E49B8CBBAEAD1F79ECF3D919784F82DC79'
    }
}
function Confirm-MeasurementModel {
    foreach ($name in $checks.Keys) {
        if ((Get-MeasurementHash (Join-Path $directory $name)) -ne $checks[$name]) {
            throw "Unexpected model file $name."
        }
    }
}
Confirm-MeasurementModel
$binary = @(Get-ChildItem -LiteralPath "$build/bin/InfiniteGPU.NativeTests" -Recurse -File -Filter 'InfiniteGPU.NativeTests.dll')
if ($binary.Count -ne 1) { throw 'Expected one native test binary.' }
$start = [Diagnostics.ProcessStartInfo]::new((Get-Command dotnet -CommandType Application | Select-Object -First 1).Source)
$start.UseShellExecute = $false
$start.CreateNoWindow = $true
$start.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
$start.WorkingDirectory = $root
$start.RedirectStandardOutput = $true
$start.RedirectStandardError = $true
foreach ($key in 'DOTNET_PROCESSOR_COUNT','OMP_NUM_THREADS','MKL_NUM_THREADS','OPENBLAS_NUM_THREADS','RAYON_NUM_THREADS') {
    $start.Environment[$key] = '1'
}
$arguments = @($binary[0].FullName,'mixed-checks')
if ($Request) {
    $prior = Join-Path $binary[0].DirectoryName 'reference/InfiniteGPU.Language.dll'
    if (!(Test-Path -LiteralPath $prior -PathType Leaf)) { throw 'Use -IncludeDecoderReference at build time.' }
    $digest = Get-MeasurementHash $prior
    $arguments += 'dense-request',$directory,$digest
}
else { $arguments += 'dense-vector',$directory }
$arguments += $Passes.ToString()
foreach ($argument in $arguments) { $start.ArgumentList.Add($argument) }
$watch = [Diagnostics.Stopwatch]::StartNew()
$process = [Diagnostics.Process]::Start($start)
try {
    $output = $process.StandardOutput.ReadToEndAsync()
    $errors = $process.StandardError.ReadToEndAsync()
    $process.WaitForExit()
    $watch.Stop()
    $lines = $output.GetAwaiter().GetResult() -split '\r?\n'
    $errorText = $errors.GetAwaiter().GetResult()
    if ($process.ExitCode) {
        if ($errorText -match 'Dense \d+x\d+, adjoint=\w+, FP32 error ratio [\d.,eE+-]+') { throw $Matches[0] }
        throw "Dense projection checks failed with code $($process.ExitCode)."
    }
}
finally { $process.Dispose() }
Confirm-MeasurementModel
$hostCpu = if ($IsWindows) { (Get-CimInstance Win32_Processor).Name }
if ($Request) {
    $rows = @($lines | Where-Object { $_ -like '{"samples":*' } | ConvertFrom-Json)
    if ($rows.Count -ne 1 -or $rows[0].samples -ne $Passes -or $rows[0].warmups -ne 8 -or
        $rows[0].threads -ne 1 -or $rows[0].referenceSha256 -ne $digest -or
        $rows[0].prior.observations.Count -ne $Passes -or $rows[0].candidate.observations.Count -ne $Passes) {
        throw 'Incomplete decoder observations.'
    }
    $report = $rows[0]
    $report | Add-Member -NotePropertyName checkpoints -NotePropertyValue $checks
    $report | Add-Member -NotePropertyName processElapsedMs -NotePropertyValue $watch.Elapsed.TotalMilliseconds
    $report | Add-Member -NotePropertyName hostCpu -NotePropertyValue $hostCpu
    $name = 'request.json'
}
else {
    $rows = @($lines | Where-Object { $_ -like '{"rows":*' } | ConvertFrom-Json)
    $checks = @($lines | Where-Object { $_ -like 'PASS dense projection and autograd *' })
    if ($rows.Count -ne 9 -or $checks.Count -ne 5 -or (Get-MeasurementHash $weights) -ne $sha256) {
        throw 'Missing dense projections, gradients or unchanged weights.'
    }
    foreach ($row in $rows) {
        if ($row.repeats -ne $Passes -or $row.warmups -ne 8 -or $row.calls -ne 1 -or $row.maxToleranceRatio -gt 1) {
            throw 'Dense projections do not match the requested measurement protocol.'
        }
    }
    $report = [ordered]@{
        schema = 1
        modelSha256 = $sha256
        logicalReadBytesPerVariant = ($rows | Measure-Object bf16ReadBytes -Sum).Sum * $Passes
        processor = $hostCpu
        processorThreads = 1
        concurrency = 1
        processElapsedMs = $watch.Elapsed.TotalMilliseconds
        weights = 'BF16'
        arithmetic = 'FP32'
        timings = 'microseconds'
        gradientChecks = $checks.Count
        energyJoules = $null
        networkBytes = 0
        billedUsd = 0
        reports = $rows
    }
    $name = 'dense.json'
}
Copy-MeasurementManifest $root $build $destination
$report | ConvertTo-Json -Depth 7 | Set-Content -LiteralPath (Join-Path $destination $name) -Encoding utf8NoBOM
Get-ChildItem -LiteralPath $destination -File | Sort-Object Name |
    ForEach-Object { '{0}  {1}' -f (Get-MeasurementHash $_.FullName), $_.Name } |
    Set-Content -LiteralPath (Join-Path $destination 'SHA256SUMS') -Encoding ascii
Write-Output $destination
