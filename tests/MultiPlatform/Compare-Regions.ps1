#Requires -Version 7.2
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Baseline,
    [Parameter(Mandatory)] [string] $Candidate,
    [switch] $RequireSameBuild
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/MeasurementHashes.ps1"

function Read-MeasurementReport {
    param([string] $Directory)
    $hashes = @{}
    foreach ($row in Get-Content -LiteralPath (Join-Path $Directory 'SHA256SUMS')) {
        if ($row -notmatch '^([a-fA-F0-9]{64})  ([a-z0-9]+\.(?:json|sha256|safetensors))$') { throw 'Invalid checksum line.' }
        $file = $Matches[2]
        $hash = $Matches[1]
        if ($hashes.ContainsKey($file) -or (Get-MeasurementHash (Join-Path $Directory $file)) -ne $hash) {
            throw "Duplicate or changed measurement file $file."
        }
        $hashes[$file] = $hash
    }
    $report = @{ Hashes = $hashes }
    foreach ($item in 'regions','host','training','sgd') {
        if (!$hashes.ContainsKey("$item.json")) { throw "Missing $item checksum." }
        $report[$item] = Get-Content -Raw -LiteralPath (Join-Path $Directory "$item.json") | ConvertFrom-Json
    }
    if ($report.regions.reports.Count -ne 4 -or $report.training.traces.Count -ne 6 -or $report.sgd.rows.Count -ne 7 -or
        $hashes['trained.safetensors'] -ne $report.training.traces[-1].afterSha256) { throw 'Incomplete corpus.' }
    if (!$report.regions.localOnly -or $report.regions.networkBytes -or $report.regions.billedUsd -or
        $report.training.networkBytes -or $report.training.billedUsd) { throw 'Unexpected network or account activity.' }
    return $report
}

function Confirm-MeasurementFields {
    param($Left, $Right, [string[]] $Fields)
    foreach ($field in $Fields) {
        $a = ConvertTo-Json -InputObject $Left.$field -Depth 8 -Compress
        $b = ConvertTo-Json -InputObject $Right.$field -Depth 8 -Compress
        if ($a -cne $b) { throw "Incomparable measurements. Changed field $field." }
    }
}

$a = Read-MeasurementReport $Baseline
$b = Read-MeasurementReport $Candidate
$sameBuild = $true
foreach ($file in 'sources.sha256','binaries.sha256') {
    if (!$a.Hashes.ContainsKey($file) -or $a.Hashes[$file] -ne $b.Hashes[$file]) { $sameBuild = $false }
}
if ($RequireSameBuild -and !$sameBuild) { throw 'Identical build manifests required.' }
Confirm-MeasurementFields $a.host $b.host 'Processors','Video'
Confirm-MeasurementFields $a.regions $b.regions 'framework','architecture','runtime','sources','providers','processorThreads','concurrency','precision','warmups'
Confirm-MeasurementFields $a.training $b.training 'precision','phaseOwner','rate','input','target','epsilon','frozenBias','forwardSha256','backwardSha256'
foreach ($i in 0..5) {
    $left = $a.training.traces[$i]
    $right = $b.training.traces[$i]
    Confirm-MeasurementFields $left $right 'step','beforeSha256','afterSha256','weight','loss','writes','replayVerified'
    Confirm-MeasurementFields $left.measured $right.measured 'residual','loss','weightGradient','inputGradient'
}
Confirm-MeasurementFields $a.sgd $b.sgd 'runtime','architecture','simd','lanes','rate','passes'
foreach ($i in 0..6) {
    Confirm-MeasurementFields $a.sgd.rows[$i] $b.sgd.rows[$i] 'count','repeat','initial','gradient','result'
}
$large = $b.sgd.rows[-1]
if ($large.count -ne 1048576 -or $large.medianGainPercent -lt 10 -or
    $large.vectorAllocatedBytes -gt $large.scalarAllocatedBytes) { Write-Warning 'Review the large SGD update.' }

foreach ($i in 0..3) {
    $left = $a.regions.reports[$i]
    $right = $b.regions.reports[$i]
    Confirm-MeasurementFields $left $right 'name','sources','program','inputs','outputs'
    foreach ($trial in $right.measurements) {
        $previous = @($left.measurements | Where-Object policy -eq $trial.policy)
        if ($previous.Count -ne 1) { throw 'Missing comparison policy.' }
        $prior = $previous[0]
        $delta = $trial.allocatedBytes.p50 - $prior.allocatedBytes.p50
        [pscustomobject]@{
            Case = $right.name
            Policy = $trial.policy
            Observed = $trial.lastRoute[-1].observed.processor
            SameBuild = $sameBuild
            BaselineCalls = $a.regions.iterations
            Calls = $b.regions.iterations
            BaselineP50Ms = $prior.elapsedMs.p50
            P50Ms = $trial.elapsedMs.p50
            P95Ms = $trial.elapsedMs.p95
            P99Ms = $trial.elapsedMs.p99
            Throughput = $trial.perSecond
            ReviewPlacement = $trial.policy -eq 'Auto' -and $right.investigatePlacement
            ReviewAllocations = $delta -gt 16KB -and $delta -gt .10 * $prior.allocatedBytes.p50
            ReviewMemory = $right.investigateMemory
        }
    }
}
