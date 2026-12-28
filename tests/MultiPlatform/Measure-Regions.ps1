[CmdletBinding()]
param(
    [string] $OutputDirectory,
    [ValidateRange(101, 10001)] [int] $Passes = 101,
    [ValidateRange(1, 10001)] [int] $ScheduledExecutions = $Passes,
    [ValidateRange(1, 120)] [int] $EnduranceMinutes,
    [ValidateRange(-1, 255)] [int] $DirectMLAdapter = -1,
    [string] $ArtifactsPath,
    [switch] $VerifiedBuild,
    [switch] $NoBuild
)

# Run with PowerShell 7 from a trusted checkout. No account, external weights or network task is used.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSVersion.Major -lt 7) { throw 'PowerShell 7 is required.' }
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../..')).Path
if (!$OutputDirectory) {
    $id = [DateTime]::UtcNow.ToString('yyyyMMddTHHmmssfffZ')
    $OutputDirectory = Join-Path $root "output/multi-platform/measurements/$id"
}
$destination = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
if (Test-Path -LiteralPath $destination) { throw "Choose a new report directory. Already present at $destination." }
$null = [IO.Directory]::CreateDirectory($destination)
if ($DirectMLAdapter -ge 0 -and !$IsWindows) { throw 'DirectML requires a Windows test host.' }
if ($EnduranceMinutes -and ($DirectMLAdapter -ge 0 -or $PSBoundParameters.ContainsKey('Passes') -or
    $PSBoundParameters.ContainsKey('ScheduledExecutions'))) {
    throw 'The separate endurance run uses a single CPU session at one call per second.'
}
if ($ArtifactsPath) {
    $ArtifactsPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($ArtifactsPath)
}
if ($VerifiedBuild) {
    if (!$NoBuild -or !$ArtifactsPath) { throw 'Use -NoBuild and the directory produced by Build-Measurements.' }
    . "$PSScriptRoot/MeasurementHashes.ps1"
    Confirm-MeasurementBuild $root $ArtifactsPath
}
$dotnet = (Get-Command dotnet -CommandType Application | Select-Object -First 1).Source
$baseArguments = @('-c', 'Release', '-m:1', '-p:UseSharedCompilation=false', '--disable-build-servers')
if ($ArtifactsPath) { $baseArguments += @('--artifacts-path', $ArtifactsPath) }
$metrics = [ordered]@{
    Schema = 1
    Processors = @()
    Video = @()
    DedicatedPeakBytes = $null
    SharedPeakBytes = $null
    Samples = 0
    CounterErrors = 0
    CounterSource = $null
    Adapter = $DirectMLAdapter
    Passes = $Passes
    ScheduledExecutions = $ScheduledExecutions
    EnergyJoules = $null
    ProcessStartToCorpusMs = $null
    GpuCounter = 'unavailable'
}
if ($IsWindows) {
    $metrics.Processors = @(Get-CimInstance Win32_Processor | Select-Object Name, NumberOfCores, NumberOfLogicalProcessors)
    $metrics.Video = @(Get-CimInstance Win32_VideoController | Select-Object Name, DriverVersion)
}

function Read-TestVideoMemory {
    param([Diagnostics.Process] $TestHost)
    if (!$IsWindows -or !$TestHost -or $TestHost.HasExited) { return }
    # WDDM counters belong to the test process and include all of its adapters.
    # Both usages are byte gauges. Prefer the previous source, but retry a transient CIM failure.
    $sources = if ($metrics.CounterSource -eq 'Raw') { 'Raw','Formatted' } else { 'Formatted','Raw' }
    foreach ($source in $sources) {
        try {
            $class = "Win32_Perf${source}Data_GPUPerformanceCounters_GPUProcessMemory"
            $instances = @(Get-CimInstance -ClassName $class -Filter "Name LIKE 'pid[_]$($TestHost.Id)[_]%'" -OperationTimeoutSec 3)
            if ($TestHost.HasExited) { return }
            if (!$instances.Count) { continue }
            $dedicated = $shared = 0L
            foreach ($instance in $instances) {
                if ($null -eq $instance.DedicatedUsage -or $null -eq $instance.SharedUsage) { throw 'Unavailable WDDM gauge.' }
                $dedicated += [long]$instance.DedicatedUsage
                $shared += [long]$instance.SharedUsage
            }
            $metrics.DedicatedPeakBytes = [Math]::Max([long]$metrics.DedicatedPeakBytes, $dedicated)
            $metrics.SharedPeakBytes = [Math]::Max([long]$metrics.SharedPeakBytes, $shared)
            $metrics.Samples++
            $metrics.GpuCounter = 'sampled'
            $metrics.CounterSource = $source
            return
        }
        catch { $metrics.CounterErrors++ }
    }
}

function Invoke-RegionMeasurement {
    param([string] $Project, [string] $Filter, [string] $Label)
    $file = "tests/InfiniteGPU.$Project/InfiniteGPU.$Project.csproj"
    if (!$NoBuild) {
        & $dotnet build $file @baseArguments
        if ($LASTEXITCODE) { throw "Compilation failed for $Project." }
    }
    $start = [Diagnostics.ProcessStartInfo]::new($dotnet)
    $start.WorkingDirectory = $root
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.Environment['DOTNET_PROCESSOR_COUNT'] = '1'
    $start.Environment['INFINITEGPU_REGION_METRICS'] = $destination
    $start.Environment['INFINITEGPU_REGION_PASSES'] = $Passes.ToString([Globalization.CultureInfo]::InvariantCulture)
    $start.Environment['INFINITEGPU_REGION_HORIZON'] = $ScheduledExecutions.ToString([Globalization.CultureInfo]::InvariantCulture)
    $null = $start.Environment.Remove('INFINITEGPU_TEST_DML_ADAPTER')
    $null = $start.Environment.Remove('INFINITEGPU_SGD_METRICS')
    $null = $start.Environment.Remove('INFINITEGPU_ENDURANCE_DIRECTORY')
    $null = $start.Environment.Remove('INFINITEGPU_ENDURANCE_MINUTES')
    if ($Label -eq 'endurance') {
        $start.Environment['INFINITEGPU_ENDURANCE_DIRECTORY'] = $destination
        $start.Environment['INFINITEGPU_ENDURANCE_MINUTES'] = $EnduranceMinutes.ToString()
    }
    if ($Label -eq 'runtime') {
        $start.Environment['INFINITEGPU_SGD_METRICS'] = $destination
        if ($DirectMLAdapter -ge 0) { $start.Environment['INFINITEGPU_TEST_DML_ADAPTER'] = $DirectMLAdapter.ToString() }
    }
    $parameters = @('test', $file, '--no-build', '--no-restore', '--filter', $Filter, '--logger', 'console;verbosity=normal') + $baseArguments
    foreach ($argument in $parameters) { $start.ArgumentList.Add($argument) }
    $watch = [Diagnostics.Stopwatch]::StartNew()
    $process = [Diagnostics.Process]::Start($start)
    $testHost = $null
    try {
        $out = $process.StandardOutput.ReadToEndAsync()
        $errors = $process.StandardError.ReadToEndAsync()
        $file = Join-Path $destination 'process-id.txt'
        $collected = $false
        while (!$process.WaitForExit(350)) {
            if ($Label -ne 'runtime' -or !(Test-Path -LiteralPath $file -PathType Leaf)) { continue }
            $number = 0
            if ([int]::TryParse((Get-Content -LiteralPath $file -Raw), [ref]$number) -and $number -gt 0) {
                if (!$collected) {
                    $metrics.ProcessStartToCorpusMs = $watch.Elapsed.TotalMilliseconds
                    $collected = $true
                    if ($IsWindows) { $testHost = Get-Process -Id $number -ErrorAction SilentlyContinue }
                }
                Read-TestVideoMemory $testHost
            }
        }
        $log = $out.GetAwaiter().GetResult() + $errors.GetAwaiter().GetResult()
        [IO.File]::WriteAllText((Join-Path $destination "$Label.log"), $log)
        if ($process.ExitCode) { throw "Test failed. See $destination/$Label.log." }
    }
    finally {
        if ($testHost) { $testHost.Dispose() }
        $process.Dispose()
    }
}

Push-Location -LiteralPath $root
try {
    if ($EnduranceMinutes) {
        Invoke-RegionMeasurement 'RuntimeTests' 'FullyQualifiedName~RegionCorpusTests.EnduranceWhenRequested' 'endurance'
        $data = Get-Content -Raw -LiteralPath (Join-Path $destination 'endurance.json') | ConvertFrom-Json
        $file = Join-Path $destination 'minutes.jsonl'
        $samples = @(Get-Content -LiteralPath $file | ConvertFrom-Json)
        $target = 60 * $EnduranceMinutes
        if ($data.seconds -lt $target -or $data.calls -ne $target -or $data.cacheHits -ne $target -or $data.afterTrim -or
            $samples.Count -ne $EnduranceMinutes -or $data.minutesSha256 -ne (Get-FileHash -LiteralPath $file).Hash) {
            throw 'Incomplete persistent session.'
        }
        for ($i = 0; $i -lt $samples.Count; $i++) {
            if ($samples[$i].cachedPrograms -ne 1 -or $samples[$i].cacheHits -ne 60 * ($i + 1)) {
                throw 'The cache did not retain the expected entry.'
            }
        }
        if ($data.investigateMemory) { Write-Warning 'Investigate post-collection private memory growth.' }
        if ($VerifiedBuild) { Copy-MeasurementManifest $root $ArtifactsPath $destination }
        Get-ChildItem -LiteralPath $destination -File |
            Where-Object { $_.Extension -in '.json', '.jsonl', '.sha256' } | Sort-Object Name |
            ForEach-Object { '{0}  {1}' -f (Get-FileHash -LiteralPath $_.FullName).Hash, $_.Name } |
            Set-Content -LiteralPath (Join-Path $destination 'SHA256SUMS') -Encoding ascii
        Write-Output $destination
        return
    }
    Invoke-RegionMeasurement 'RuntimeTests' 'FullyQualifiedName~RegionCorpusTests.ReproducibleInputsResultsAndPlacement|FullyQualifiedName~SgdKernelTests' 'runtime'
    Invoke-RegionMeasurement 'PartitionTests' 'FullyQualifiedName~TrainingStepOwnershipTests' 'training'
    foreach ($file in 'sgd.json', 'regions.json', 'training.json', 'trained.safetensors') {
        if (!(Test-Path -LiteralPath (Join-Path $destination $file) -PathType Leaf)) {
            throw "Missing $file. Check the Release binaries and the selected tests."
        }
    }
    $training = Get-Content -LiteralPath (Join-Path $destination 'training.json') -Raw | ConvertFrom-Json
    $hash = (Get-FileHash -LiteralPath (Join-Path $destination 'trained.safetensors') -Algorithm SHA256).Hash
    if ($training.traces.Count -ne 6 -or $training.traces[-1].afterSha256 -ne $hash) { throw 'Unexpected final checkpoint.' }
    $metrics | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $destination 'host.json') -Encoding utf8NoBOM
    $data = Get-Content -LiteralPath (Join-Path $destination 'regions.json') -Raw | ConvertFrom-Json
    if ($data.iterations -ne $Passes -or $data.scheduledExecutions -ne $ScheduledExecutions -or $data.reports.Count -ne 4) {
        throw 'Unexpected sample count or placement horizon.'
    }
    foreach ($item in $data.reports) {
        if ($item.investigatePlacement -or $item.investigateMemory) {
            Write-Warning "Review $($item.name) on the same host and repeat the measurement."
        }
    }
    if ($VerifiedBuild) { Copy-MeasurementManifest $root $ArtifactsPath $destination }
    Get-ChildItem -LiteralPath $destination -File |
        Where-Object { $_.Extension -in '.json', '.safetensors', '.sha256' } | Sort-Object Name |
        ForEach-Object { '{0}  {1}' -f (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash, $_.Name } |
        Set-Content -LiteralPath (Join-Path $destination 'SHA256SUMS') -Encoding ascii
    Write-Output $destination
}
finally { Pop-Location }
