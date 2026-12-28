#requires -Version 7.4
[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Evidence.ps1"
. "$PSScriptRoot/Runner.ps1"
$root = [IO.Path]::GetFullPath("$PSScriptRoot/../..")

function Assert-MatrixCheck {
    param([bool]$Condition, [string]$Name)
    if (!$Condition) { throw "Matrix check failed. $Name" }
}

Assert-MatrixCheck ((Get-MatrixExecutable 'root' 'compute/InfiniteGPU.Node' '') -eq
    'root/compute/InfiniteGPU.Node/bin/Release/net11.0/win-x64/InfiniteGPU.Node.exe') 'Default node path.'
Assert-MatrixCheck ((Get-MatrixExecutable 'root' 'compute/InfiniteGPU.Node' 'out') -eq
    'out/bin/InfiniteGPU.Node/release_win-x64/InfiniteGPU.Node.exe') 'Isolated node path.'
Assert-MatrixCheck ((Get-MatrixExecutable 'root' 'tests/InfiniteGPU.ClusterTests' 'out') -eq
    'out/bin/InfiniteGPU.ClusterTests/release/InfiniteGPU.ClusterTests.exe') 'Isolated cluster path.'
$state = @{}
$required = @('Cluster','Branch-2-Personal','Region-1','Region-2')
foreach ($line in @(
    'PASS ONNX desktop cluster, authenticated HTTP + SignalR + LocalDB + Azurite.',
    'PASS delegated Python branch with 2 calls via Personal, outputs and transfer ceilings verified.',
    'Verified region 1, 2 operations, 549 bytes.',
    'Verified region 2, 5 operations, 1295 bytes.',
    'Authorization: local-test-sentinel',
    'PASS unreviewed output local-test-sentinel'
)) { Add-MatrixEvidence $state $line }
Assert-MatrixCheck ($state.Count -eq 4) 'Only allowlisted markers survive.'
Add-MatrixEvidence $state 'at local-test-sentinel/ClusterScenario.cs:line 444'
Assert-MatrixCheck ($state.ContainsKey('ClusterScenario-444')) 'Diagnostic without filesystem path.'
Assert-MatrixCheck ((Get-MatrixOutcome $state $required 0 $false) -eq 'Passed') 'Complete inference.'
Assert-MatrixCheck ((Get-MatrixOutcome $state ($required + 'Region-3') 0 $false) -eq 'Incomplete') 'Missing gradient.'
Assert-MatrixCheck ((Get-MatrixOutcome $state @('Branch-2-Mixed') 0 $false) -eq 'Incomplete') 'Wrong destination.'
Assert-MatrixCheck ((Get-MatrixOutcome $state @('Branch-5-Personal') 0 $false) -eq 'Incomplete') 'Grouped regions cannot pass an eager test.'
Assert-MatrixCheck ((Get-MatrixOutcome $state $required 1 $false) -eq 'Failed') 'Cleanup after success.'
Assert-MatrixCheck ((Get-MatrixOutcome $state $required 0 $true) -eq 'Timeout') 'Watchdog.'
Add-MatrixEvidence $state 'System.TimeoutException: local-test-sentinel'
Assert-MatrixCheck ((Get-MatrixOutcome $state $required 0 $false) -eq 'Review') 'Timeout diagnostic.'
$diagnostics = @{}
Add-MatrixEvidence $diagnostics 'Batch 2: Assigned local-test-sentinel'
Add-MatrixEvidence $diagnostics 'Batch 0: local-test-sentinel'
Add-MatrixEvidence $diagnostics 'Provider 124: Worker failure in RunWorkerLoopAsync (local-test-sentinel)'
Add-MatrixEvidence $diagnostics 'Unhandled exception. System.TimeoutException: local-test-sentinel'
Assert-MatrixCheck ($diagnostics.Count -eq 5 -and $diagnostics.ContainsKey('Diagnostic-Assigned') -and
    $diagnostics.ContainsKey('Worker-RunWorkerLoopAsync') -and $diagnostics.ContainsKey('TerminalTimeout') -and
    ($diagnostics.Keys -join ',') -notmatch 'sentinel|124') 'Keep statuses without job reasons, worker IDs or free-form messages.'
Assert-MatrixCheck ((Get-MatrixOutcome $diagnostics @() 1 $false) -eq 'Failed') 'Terminal timeout remains a failure.'
Assert-MatrixCheck ((Get-MatrixOutcome @{} @('Cluster') 0 $false) -eq 'Incomplete') 'Compilation is insufficient.'
$faults = @{}
Add-MatrixEvidence $faults 'PASS region Mixed, offline owner, destination recovery, active cancellation, closed quote.'
Add-MatrixEvidence $faults 'PASS native Train Mixed owner offline during retry, old tickets refused, failed rank uncharged. local-test-sentinel'
Assert-MatrixCheck ($faults.Count -eq 0) 'Outdated or appended markers cannot certify fault handling.'
Add-MatrixEvidence $faults 'PASS region Mixed inference offline owner, exact expiry, profile loss, retry, cancelled without charge.'
Add-MatrixEvidence $faults 'PASS native Inference Mixed owner offline during retry, old tickets refused, failed rank uncharged.'
Add-MatrixEvidence $faults 'PASS LoRA Personal exact expiry refused before admission, refreshed quote retained the ceiling.'
$missing = @('Offline-forward-Mixed','Retry-Train-Mixed','LoraExpiry-Mixed')
foreach ($key in $missing) {
    Assert-MatrixCheck ((Get-MatrixOutcome $faults @($key) 0 $false) -eq 'Incomplete') 'Missing workload-specific failure or destination.'
}
Add-MatrixEvidence $faults 'PASS region Mixed forward offline owner, exact expiry, profile loss, retry, cancelled without charge.'
Add-MatrixEvidence $faults 'PASS native Train Mixed owner offline during retry, old tickets refused, failed rank uncharged.'
Add-MatrixEvidence $faults 'PASS LoRA Mixed exact expiry refused before admission, refreshed quote retained the ceiling.'
Assert-MatrixCheck ((Get-MatrixOutcome $faults $missing 0 $false) -eq 'Passed') 'Complete targeted fault controls.'
$rankChecks = @{}
Add-MatrixEvidence $rankChecks 'PASS Mixed: 24 v6 training leases, stale protocol excludes authorization, cohort and payment.'
Add-MatrixEvidence $rankChecks 'PASS Mixed: 4 v5 training leases, stale protocol excludes authorization, cohort and payment.'
Assert-MatrixCheck ($rankChecks.Count -eq 0) 'Neither a different rank count nor a retired protocol covers the four-worker cohort.'
foreach ($destination in 'Network','Personal','Mixed') {
    Add-MatrixEvidence $rankChecks "PASS ${destination}: 4 v6 training leases, stale protocol excludes authorization, cohort and payment."
    Assert-MatrixCheck ($rankChecks.ContainsKey("StaleLoRA-$destination")) 'Exact rank, protocol and destination required.'
}
$profiles = @{}
Add-MatrixEvidence $profiles 'PASS worker protocol V5, profiled registration.'
Add-MatrixEvidence $profiles 'OK independent V6 engines, V5 compatibility, unified memory, bandwidth, consent and lease downgrade.'
Add-MatrixEvidence $profiles 'PASS V5/V4/V5 model and stage authorization, owner reads, stale upload refused before storage.'
Assert-MatrixCheck ($profiles.Count -eq 0) 'Retired worker contracts cannot qualify the current release.'
Add-MatrixEvidence $profiles 'OK independent V6 engines, V4/V5 refused, unified memory, bandwidth, consent and lease revocation.'
Add-MatrixEvidence $profiles 'OK typed V6 SignalR registration, V4/V5 refused, owner limits and rejection before lease.'
Add-MatrixEvidence $profiles 'PASS V6 model and stage authorization, owner reads, stale upload refused before storage.'
Assert-MatrixCheck ((Get-MatrixOutcome $profiles @('Registration','Profiles','ProfileRevoked') 0 $false) -eq 'Passed') 'V6 registration, invalid contracts and revocation.'
$mobile = @{}
Add-MatrixEvidence $mobile 'OK phone sharing. Authenticated session, live off/on/off/on, public only when enabled, private refused, desktop retained.'
Add-MatrixEvidence $mobile 'PASS direct region signaling, owner, consent, active lease, connection, single-use response.'
Assert-MatrixCheck ((Get-MatrixOutcome $mobile @('Phone','Direct','RevokedAnswer') 0 $false) -eq 'Incomplete') 'Missing revocation.'
Add-MatrixEvidence $mobile 'PASS direct answer revoked on disconnect, consent withdrawal, suspend and lease completion.'
Assert-MatrixCheck ((Get-MatrixOutcome $mobile @('Phone','Direct','RevokedAnswer') 0 $false) -eq 'Passed') 'Phone policy and signaling.'
$phase = @{}
Add-MatrixEvidence $phase 'PASS CPU-only training prices, frozen decoder projection measured without a GPU premium, unqualified settlements refused.'
Add-MatrixEvidence $phase 'PASS training region CPU and memory ceilings in all destinations, no accelerator hold or debit.'
Assert-MatrixCheck ($phase.Count -eq 0) 'Superseded CPU-only checks cannot certify phase-specific eligibility.'
Add-MatrixEvidence $phase 'PASS qualified pure phases only, CPU-only training steps, frozen projections without premium, unverified meters refused.'
Add-MatrixEvidence $phase 'PASS maximum phase quote across authorized processors, missing probes keep physical CPU price in all destinations.'
Add-MatrixEvidence $phase 'PASS unqualified training profiles rejected before hold and invalid worker or reducer accelerator reports rejected before settlement.'
Assert-MatrixCheck ((Get-MatrixOutcome $phase @('TrainingProfiles','PhasePrices','StepAdmission') 0 $false) -eq 'Passed') 'Processor eligibility from quote to settlement.'
Add-MatrixEvidence $phase 'PASS CPU compilation, ONNX step and reduction pools, unqualified compilers rejected.'
Assert-MatrixCheck ((Get-MatrixOutcome $phase @('CompilerRates','CompilerCounters') 0 $false) -eq 'Incomplete') 'Missing compiler counter checks.'
Add-MatrixEvidence $phase 'PASS ONNX compiler rejects token, accelerator and shared memory counters before settlement.'
Assert-MatrixCheck ((Get-MatrixOutcome $phase @('CompilerRates','CompilerCounters') 0 $false) -eq 'Passed') 'Compiler price and source counters.'

$matrix = @{}
foreach ($split in 'Inputs','Tensor','Layers') {
    Add-MatrixEvidence $matrix "Submitted paired-onnx, split=$split, personal=False, mixed=True."
    Add-MatrixEvidence $matrix "PASS training paired-onnx split=$split, 2 updates, 3 runs, 2 cross-PC links, max parameter error 1.112E-007, restart loss 1.25."
    Add-MatrixEvidence $matrix "PASS inference portable-bert split=$split, 4 runs, 2 cross-PC links, batch=2."
    Assert-MatrixCheck ($matrix.ContainsKey("Mixed-paired-onnx-$split") -and
        $matrix.ContainsKey("Passed-paired-onnx-$split") -and
        $matrix.ContainsKey("Passed-portable-bert-$split")) 'Three placement variants.'
}
Add-MatrixEvidence $matrix 'PASS LoRA Mixed bound to the accepted training quote.'
Add-MatrixEvidence $matrix 'PASS LoRA frozen base SHA-256 unchanged, checkpoint repartitioned from 4 to 3 ranks.'
Add-MatrixEvidence $matrix 'PASS offline decoder and LoRA via Mixed, verified grants and restored checkpoints.'
Add-MatrixEvidence $matrix 'PASS tensor update 8, loss 0,45, 1792 factors, max error 1,160E-005.'
Assert-MatrixCheck ($matrix.ContainsKey('Native-Mixed') -and !$matrix.ContainsKey('Native-Personal') -and
    $matrix.ContainsKey('Version-8') -and $matrix.ContainsKey('LoraQuote-Mixed') -and $matrix.ContainsKey('FrozenBase') -and
    !$matrix.ContainsKey('LoraQuote-Personal')) 'Native destination and local number formatting.'

$sample = Invoke-MatrixProcess $root (Get-Process -Id $PID).Path @('-NoProfile','-NonInteractive','-Command',
    '[Console]::Error.WriteLine("local-test-sentinel"); [Console]::WriteLine("Verified region 1, 2 operations, 549 bytes.")'
) @('Region-1') 1
Assert-MatrixCheck ($sample.Outcome -eq 'Passed' -and $sample.Observed -ceq 'Region-1') 'Both streams are sanitized.'

$report = & "$PSScriptRoot/Invoke-Matrix.ps1" 6>&1
$marker = $report | Where-Object { "$_" -match '^K1/[A-Za-z0-9-]+ ' } | Select-Object -First 1
$folder = "$root/output/multi-platform/$("$marker".Split(' ')[0])"
$summary = @(Import-Csv -LiteralPath "$folder/matrix.tsv" -Delimiter ([char]9))
$benches = @(Import-Csv -LiteralPath "$folder/benches.tsv" -Delimiter ([char]9))
Assert-MatrixCheck (@($benches | Where-Object { $_.Id -match '^(Network|Personal|Mixed)-' -and $_.Expected -notmatch '\bV6\b' }).Count -eq 0) 'Every execution must confirm a current worker.'
Assert-MatrixCheck ($summary.Count -eq 21 -and $benches.Count -eq 27) 'Seven workloads, three targets and nine controls.'
Assert-MatrixCheck (($benches | Where-Object Id -eq 'Broker').Expected -match
    'BrokerRecovery,BrokerFollower,BrokerDeadline,BrokerBudget,StaleLoRA-Network,StaleLoRA-Personal,StaleLoRA-Mixed,Cleanup') 'One shared native transport control.'
Assert-MatrixCheck (@($summary | Where-Object Status -ne 'Planned').Count -eq 0) 'No execution in plan mode.'
foreach ($group in ($summary | Group-Object Workload)) {
    Assert-MatrixCheck (($group.Group.Destination -join ',') -ceq 'Network,Personal,Mixed') 'Each destination is unique.'
}
Assert-MatrixCheck (@($summary | Where-Object { $_.Bench -notin $benches.Id }).Count -eq 0) 'Each row references a bench.'
Assert-MatrixCheck (@($benches | Where-Object { !$_.Expected }).Count -eq 0) 'Each bench requires execution evidence.'
foreach ($destination in 'Network','Personal','Mixed') {
    $native = ($benches | Where-Object Id -eq "$destination-Native").Expected.Split(',')
    foreach ($key in 'LoraExpiry','LoraRecovery','Retry-Inference','Retry-Train','DecoderPrice') {
        Assert-MatrixCheck ($native -contains "$key-$destination") "Missing $key in $destination."
    }
    Assert-MatrixCheck (($benches | Where-Object Id -eq 'Placement').Expected.Split(',') -contains
        "Recovered-$destination") "ONNX recovery missing in $destination."
}
Assert-MatrixCheck (($benches | Where-Object Id -eq 'Quotes').Expected -match
    'TrainingExpiry,TrainingRecovery-Network,TrainingRecovery-Personal,TrainingRecovery-Mixed') 'Quote and checkpoint controls.'
$checkpoints = @{}
foreach ($destination in 'Network','Personal','Personal') {
    Add-MatrixEvidence $checkpoints "PASS ONNX training $destination worker disconnected, reduced profile rejected, timeout and stale checkpoint refused."
}
Assert-MatrixCheck ($checkpoints.Count -eq 2 -and !$checkpoints.ContainsKey('TrainingRecovery-Mixed')) 'Duplicated private recovery cannot qualify Mixed.'
Add-MatrixEvidence $checkpoints 'PASS ONNX training Mixed worker disconnected, reduced profile rejected, timeout and stale checkpoint refused.'
Assert-MatrixCheck ($checkpoints.Count -eq 3) 'Three destination-specific training recoveries.'
$quota = @{}
$requiredQuota = @('ConfiguredQuota','Operations-Network','Operations-Personal','Operations-Mixed')
$regions = $benches | Where-Object Id -eq 'Regions'
$phaseRequired = @('TrainingProfiles','PhasePrices','PhaseCoverage','PhaseRace','PhaseRecovery',
    'Measured-Network-forward-gpu','Measured-Network-backward-npu',
    'Measured-Personal-forward-npu','Measured-Personal-backward-gpu',
    'Measured-Mixed-forward-gpu','Measured-Mixed-backward-npu')
foreach ($key in $phaseRequired) {
    Assert-MatrixCheck ($key -cin $regions.Expected.Split(',')) "Missing $key in the region admission bench."
}
Add-MatrixEvidence $phase 'PASS phase qualification requires matching phase, device, CPU sizes, consent and all arithmetic families.'
Add-MatrixEvidence $phase 'PASS concurrent phase probe swap before SQL completion invalidates the settlement.'
foreach ($sample in 'Network forward gpu','Network backward npu','Personal forward npu','Personal backward gpu',
        'Mixed forward gpu','Mixed backward gpu','Network backward npu') {
    Add-MatrixEvidence $phase "PASS measured $sample, fresh profile, placement, memory, storage, replay and frozen debit."
}
Add-MatrixEvidence $phase 'PASS measured Mixed backward npu, fresh profile, placement, memory, storage, replay and frozen debit. extra'
$recovered = 'PASS revoked GPU training probe blocks heartbeat and output, fresh CPU grant preserves phase and debits once.'
Add-MatrixEvidence $phase $recovered
Assert-MatrixCheck ((Get-MatrixOutcome $phase $phaseRequired 0 $false) -eq 'Incomplete') 'Wrong device, duplicate or appended text cannot qualify the Mixed backward pass.'
Add-MatrixEvidence $phase 'PASS measured Mixed backward npu, fresh profile, placement, memory, storage, replay and frozen debit.'
Assert-MatrixCheck ((Get-MatrixOutcome $phase $phaseRequired 0 $false) -eq 'Passed') 'Measured phases, concurrent revocation and CPU reassignment.'
foreach ($key in 'PhaseRace','PhaseRecovery','PhaseCoverage') {
    $missing = $phase.Clone()
    $missing.Remove($key)
    Assert-MatrixCheck ((Get-MatrixOutcome $missing $phaseRequired 0 $false) -eq 'Incomplete') "Missing $key must withhold proof."
}
$capacity = @{}
$neededCapacity = @('Capacity-Network','Capacity-Personal','Capacity-Mixed')
foreach ($key in $neededCapacity) {
    Assert-MatrixCheck ($regions.Expected -match "\b$key\b") "Missing $key in the region admission bench."
}
Add-MatrixEvidence $capacity 'PASS three simultaneous simulated Network offers, NPU upload 100 to 10 Mbps, GPU dedicated VRAM boundary minus 1 byte, CPU retry, 1 debit.'
Add-MatrixEvidence $capacity 'PASS three simultaneous simulated Personal offers, NPU upload 100 to 10 Mbps, GPU shared RAM boundary minus 1 byte, CPU retry, 0 debit.'
Add-MatrixEvidence $capacity 'PASS three simultaneous simulated Mixed offers, NPU upload 100 to 10 Mbps, GPU shared RAM boundary minus 1 byte, CPU retry, 1 debit.'
Assert-MatrixCheck ((Get-MatrixOutcome $capacity $neededCapacity 0 $false) -eq 'Incomplete') 'Private recovery cannot charge the owner.'
Add-MatrixEvidence $capacity 'PASS three simultaneous simulated Mixed offers, NPU upload 100 to 10 Mbps, GPU shared RAM boundary minus 1 byte, CPU retry, 0 debit.'
Assert-MatrixCheck ((Get-MatrixOutcome $capacity $neededCapacity 0 $false) -eq 'Passed') 'Three-way capacity and recovery proof.'
Assert-MatrixCheck ($regions.Expected -match '\bCompilerRates\b' -and
    ($benches | Where-Object Id -eq 'Recovery').Expected -match '\bCompilerCounters\b') 'Compiler controls must be required.'
foreach ($key in $requiredQuota) {
    Assert-MatrixCheck ($regions.Expected -match "\b$key\b") "Missing $key in the region admission bench."
}
Add-MatrixEvidence $quota 'PASS configured Python quota 8192 calls, 2097152 operations, exact ceiling and no charge.'
foreach ($destination in 'Network','Personal','Personal') {
    Add-MatrixEvidence $quota "PASS region $destination, exact cumulative operation budget across retries."
}
Assert-MatrixCheck ((Get-MatrixOutcome $quota $requiredQuota 0 $false) -eq 'Incomplete') 'Duplicate proofs cannot replace another destination.'
Add-MatrixEvidence $quota 'PASS region Mixed, exact cumulative operation budget across retries.'
Assert-MatrixCheck ((Get-MatrixOutcome $quota $requiredQuota 0 $false) -eq 'Passed') 'Configured limits and cumulative operation budgets verified.'
$overlap = @{}
Add-MatrixEvidence $overlap 'Verified native grants, total=3, personal=2, compiler=0, dataOnly=True, captureAbsent=False.'
Assert-MatrixCheck ((Get-MatrixOutcome $overlap @('Owner','Network','Overlap') 0 $false) -eq 'Incomplete') 'Grants alone cannot prove overlap.'
Add-MatrixEvidence $overlap 'PASS Mixed overlapping delegated leases, owner and network, independent results.'
Assert-MatrixCheck ((Get-MatrixOutcome $overlap @('Owner','Network','Overlap') 0 $false) -eq 'Passed') 'Both providers executed and held simultaneous leases.'
foreach ($job in 'Mixed-Dynamic','Mixed-Gradients') {
    $item = $benches | Where-Object Id -eq $job
    Assert-MatrixCheck ($item.Expected -match 'Owner' -and $item.Expected -match 'Network' -and
        $item.Expected -match 'Overlap') 'Mixed regions require simultaneous leases.'
}
$report = & "$PSScriptRoot/Invoke-Matrix.ps1" -Workload Dynamic -ControlsOnly 6>&1
$marker = $report | Where-Object { "$_" -match '^K1/[A-Za-z0-9-]+ ' } | Select-Object -First 1
$folder = "$root/output/multi-platform/$("$marker".Split(' ')[0])"
$controls = @(Import-Csv -LiteralPath "$folder/benches.tsv" -Delimiter ([char]9))
Assert-MatrixCheck (($controls.Id -join ',') -ceq 'Regions,Profiles,Phone' -and
    $controls[0].Expected -match 'Offline-inference-Network,Offline-inference-Personal,Offline-inference-Mixed' -and
    $controls[0].Expected -match 'Offline-forward-Network,Offline-forward-Personal,Offline-forward-Mixed' -and
    $controls[0].Expected -match 'Backward-Network,Backward-Personal,Backward-Mixed') 'Offline owner, backward recovery and phone sharing controls.'
$report = & "$PSScriptRoot/Invoke-Matrix.ps1" -Workload Dynamic -ControlsOnly -RegionOutputs 6>&1
$marker = $report | Where-Object { "$_" -match '^K1/[A-Za-z0-9-]+ ' } | Select-Object -First 1
$folder = "$root/output/multi-platform/$("$marker".Split(' ')[0])"
$controls = @(Import-Csv -LiteralPath "$folder/benches.tsv" -Delimiter ([char]9))
Assert-MatrixCheck (($controls.Id -join ',') -ceq 'RegionOutput-Network,RegionMove-Network,RegionOutput-Personal,RegionMove-Personal,RegionOutput-Mixed,RegionMove-Mixed,Regions,Profiles,Phone' -and
    $controls[6].Expected -match 'OutputLease,Retired-Network,Retired-Personal,Retired-Mixed') 'Output reauthorization and closure controls.'
$reuse = @{}
Add-MatrixEvidence $reuse 'Verified native grants, total=2, personal=2, compiler=0, dataOnly=True, captureAbsent=False.'
Add-MatrixEvidence $reuse 'PASS worker protocol V6, profiled registration.'
Add-MatrixEvidence $reuse 'PASS ONNX desktop cluster, authenticated HTTP + SignalR + LocalDB + Azurite.'
Add-MatrixEvidence $reuse 'PASS region output reuse Mixed, no extra upload and full transfer ceiling.'
Add-MatrixEvidence $reuse 'PASS region same-provider reuse, 2 grants, 1 process, 1 compiled session, 376 bytes read.'
Assert-MatrixCheck ((Get-MatrixOutcome $reuse $controls[4].Expected.Split(',') 0 $false) -eq 'Incomplete') 'Missing output retirement.'
Add-MatrixEvidence $reuse 'PASS region one SignalR release retired the isolated worker before its idle deadline.'
Assert-MatrixCheck ((Get-MatrixOutcome $reuse $controls[4].Expected.Split(',') 0 $false) -eq 'Passed') 'Reused output and released process.'
Assert-MatrixCheck ((Get-MatrixOutcome $reuse $controls[2].Expected.Split(',') 0 $false) -eq 'Incomplete') 'Wrong reuse destination.'
Assert-MatrixCheck ((Get-MatrixOutcome $reuse $controls[5].Expected.Split(',') 0 $false) -eq 'Incomplete') 'No provider switch.'
Add-MatrixEvidence $reuse 'PASS region output, switched provider, two grants, read 376 bytes per provider, no sender retry.'
Add-MatrixEvidence $reuse 'Verified native grants, total=2, personal=1, compiler=0, dataOnly=True, captureAbsent=False.'
Assert-MatrixCheck ((Get-MatrixOutcome $reuse $controls[5].Expected.Split(',') 0 $false) -eq 'Passed') 'Physical output consumed by another provider.'
$report = & "$PSScriptRoot/Invoke-Matrix.ps1" -Workload Gradients -ControlsOnly -RegionTraining -Capture "$root/artifacts/engine-v2/Capture/runtime.zip" 6>&1
$marker = $report | Where-Object { "$_" -match '^K1/[A-Za-z0-9-]+ ' } | Select-Object -First 1
$folder = "$root/output/multi-platform/$("$marker".Split(' ')[0])"
$controls = @(Import-Csv -LiteralPath "$folder/benches.tsv" -Delimiter ([char]9) | Where-Object Id -like 'TrainingResume-*')
Assert-MatrixCheck ($controls.Count -eq 3) 'Three supplementary checkpoint restart controls.'
$resume = @{}
Add-MatrixEvidence $resume 'PASS region training loss 0.253125 to 0.22837946, predictions, both gradients and two sender SGD updates verified.'
Add-MatrixEvidence $resume 'PASS region training final checkpoint reopens with the reviewed source and fresh inputs.'
Add-MatrixEvidence $resume 'PASS region training, four forward and two backward CPU grants. All updates stayed on the requester.'
Add-MatrixEvidence $resume 'PASS region training Mixed, 2 closed quotes, 0 external debits, 6 personal completions, no open hold or duplicate charge.'
Add-MatrixEvidence $resume 'PASS region training Personal, 2 closed quotes, 1 external debits, 5 personal completions, no open hold or duplicate charge.'
Assert-MatrixCheck ($resume.Count -eq 3) 'Reject mixed without a network payment and private with any payment.'
Add-MatrixEvidence $resume 'PASS region training Mixed, 2 closed quotes, 3 external debits, 3 personal completions, no open hold or duplicate charge.'
Add-MatrixEvidence $resume 'Verified native grants, total=7, personal=4, compiler=0, dataOnly=True, captureAbsent=False.'
Add-MatrixEvidence $resume 'PASS worker protocol V6, profiled registration.'
Add-MatrixEvidence $resume 'PASS ONNX desktop cluster, authenticated HTTP + SignalR + LocalDB + Azurite.'
$needed = ($controls | Where-Object Id -eq 'TrainingResume-Mixed').Expected.Split(',')
Assert-MatrixCheck ((Get-MatrixOutcome $resume $needed 0 $false) -eq 'Incomplete') 'Missing provider interruption.'
Add-MatrixEvidence $resume 'PASS region recovery, both wrong destinations rejected, one identical HTTP retry, one SignalR disconnect, new device and lease, duplicate result acknowledged.'
Assert-MatrixCheck ((Get-MatrixOutcome $resume $needed 0 $false) -eq 'Passed') 'Two quotes, a real restart and exactly one payment per winning network lease.'
$report = & "$PSScriptRoot/Invoke-Matrix.ps1" -Workload Dynamic -ControlsOnly -RegionBoundaries 6>&1
$marker = $report | Where-Object { "$_" -match '^K1/[A-Za-z0-9-]+ ' } | Select-Object -First 1
$folder = "$root/output/multi-platform/$("$marker".Split(' ')[0])"
$controls = @(Import-Csv -LiteralPath "$folder/benches.tsv" -Delimiter ([char]9))
$markdown = Get-Content "$folder/matrix.md" -Raw
Assert-MatrixCheck ($controls.Count -eq 12 -and $markdown.Contains('RegionWide-Network') -and
    $markdown.Contains('EagerTraining-Mixed')) 'Nine region boundary checks and three cross-cutting controls.'
foreach ($destination in 'Network','Personal','Mixed') {
    foreach ($count in 3,5,14) {
        $mode = switch ($count) { 3 { 'RegionWide' } 5 { 'EagerInference' } 14 { 'EagerTraining' } }
        $needed = ($controls | Where-Object Id -eq "$mode-$destination").Expected.Split(',')
        $proof = @{ Cluster = 1; V6 = 1 }
        $own = if ($destination -eq 'Network') { 0 } else { $count }
        if ($count -eq 3) {
            Add-MatrixEvidence $proof "PASS region wide $destination, 129 outputs in order, two forward grants and one backward grant."
            $last = 'PASS region wide, five uploads, verified predecessor, separate phase, exact operation budget and closed hold.'
        } else {
            Add-MatrixEvidence $proof "PASS delegated Python branch with $count calls via $destination, outputs and transfer ceilings verified."
            for ($step = 1; $step -lt $count; ++$step) {
                Add-MatrixEvidence $proof "Verified region $step, $step operations, 408 bytes."
            }
            Add-MatrixEvidence $proof "Verified region $count, 2 operations, 408 bytes."
            $last = "Verified region $count, $count operations, 408 bytes."
        }
        Add-MatrixEvidence $proof "Verified native grants, total=$count, personal=$own, compiler=0, dataOnly=True, captureAbsent=False."
        Assert-MatrixCheck ((Get-MatrixOutcome $proof $needed 0 $false) -eq 'Incomplete') 'Missing completion or grant count.'
        Add-MatrixEvidence $proof $last
        Assert-MatrixCheck ((Get-MatrixOutcome $proof $needed 0 $false) -eq 'Passed') "Missing $mode evidence for $destination."
        $proof.Remove("RegionGrants-$count")
        Add-MatrixEvidence $proof "Verified native grants, total=$count, personal=$own, compiler=1, dataOnly=True, captureAbsent=False."
        Assert-MatrixCheck ((Get-MatrixOutcome $proof $needed 0 $false) -eq 'Incomplete') 'Reject a compiler lease.'
    }
}
Write-Host 'PASS 21 matrix cases, evidence, scope, timeout, failure, training restart, region boundaries and stream redaction.'
