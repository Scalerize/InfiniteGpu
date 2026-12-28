#requires -Version 7.4
[CmdletBinding()]
param(
    [switch]$Run,
    [switch]$SkipBuild,
    [ValidateSet('Network','Personal','Mixed')][string[]]$Destination = @('Network','Personal','Mixed'),
    [ValidateSet('Onnx','PyTorch','Dynamic','Gradients','Hub','Training','Lora')]
    [string[]]$Workload = @('Onnx','PyTorch','Dynamic','Gradients','Hub','Training','Lora'),
    [string]$Fixtures,
    [string]$Capture = $env:INFINITEGPU_TEST_CAPTURE,
    [string]$Azurite,
    [string]$VisionFixture,
    [string]$ArtifactsPath,
    [ValidateRange(0,1048576)][int]$MinimumFreeMiB = 0,
    [switch]$SkipControls,
    [switch]$ControlsOnly,
    [switch]$RegionTraining,
    [switch]$RegionOutputs,
    [switch]$RegionBoundaries,
    [ValidateRange(12,120)][int]$WatchdogMinutes = 40
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ($ControlsOnly -and $SkipControls) { throw 'Choose either -ControlsOnly or -SkipControls.' }
if ($RegionTraining -and $SkipControls) { throw 'Region training recovery is a supplementary control.' }
if ($RegionOutputs -and $SkipControls) { throw 'Retained outputs are a supplementary control.' }
if ($RegionBoundaries -and $SkipControls) { throw 'Region boundary checks are supplementary controls.' }
. "$PSScriptRoot/Evidence.ps1"
. "$PSScriptRoot/Runner.ps1"
$root = [IO.Path]::GetFullPath("$PSScriptRoot/../..")
if (!$Fixtures) { $Fixtures = "$root/artifacts/engine-v2/fixtures" }
if (!$Capture) { $Capture = "$root/artifacts/engine-v2/Capture/runtime.zip" }
if (!$Azurite) { $Azurite = "$root/artifacts/api-test-azurite/node_modules/azurite/dist/src/blob/main.js" }
foreach ($key in 'Fixtures','Capture','Azurite','VisionFixture','ArtifactsPath') {
    $value = Get-Variable -Name $key -ValueOnly
    if (!$value) { continue }
    $full = [IO.Path]::GetFullPath($value)
    if ($full.StartsWith('\\') -or $value -match '^\w+://') { throw 'Only local fixture paths are supported.' }
    Set-Variable -Name $key -Value $full
}
if ($Run -and !$IsWindows) { throw 'Windows x64, LocalDB and AppContainer are required.' }
if ($Run -and ([IO.Path]::GetFileName($Capture) -notin 'runtime.zip','runtime.index' -or
    $Azurite -notmatch '[\\/]azurite[\\/]dist[\\/]src[\\/]blob[\\/]main\.js$')) {
    throw 'Expected a desktop runtime and the local Azurite Blob entry point.'
}

$plans = [Collections.Generic.List[object]]::new()
$rows = [Collections.Generic.List[object]]::new()
$projects = @{
    Onnx = 'tests/InfiniteGPU.OnnxClusterTests'
    Dispatch = 'tests/InfiniteGPU.DispatchTests'
    Execution = 'tests/InfiniteGPU.ExecutionTests'
    Node = 'compute/InfiniteGPU.Node'
    Native = 'tests/InfiniteGPU.ClusterTests'
}
$node = Get-MatrixExecutable $root $projects.Node $ArtifactsPath
$pairs = @("$Fixtures/paired-onnx/model.onnx", "$Fixtures/paired-transformers/inference/model.onnx",
    "$Fixtures/paired-transformers/inference/manifest.json")
foreach ($source in 'paired-onnx','paired-transformers') {
    $pairs += @("$Fixtures/$source/input_ids.npy", "$Fixtures/$source/attention_mask.npy",
        "$Fixtures/$source/expected/logits.npy")
}
# The SGD fixture contains an independent training program and trajectory.
# It does not open either of the two models used for inference.
$training = @('steps.json','request.json','input_ids.npy','attention_mask.npy','labels.npy',
    'out/model.onnx','out/manifest.json','out/optimizer.onnx','out/training.onnx','out/initial.ckpt',
    'expected/loss.npy','expected/gradient0.npy','expected/gradient1.npy','expected/logits.npy') |
    ForEach-Object { "$Fixtures/paired-onnx/$_" }
$workloads = [ordered]@{
    Onnx = 'Inférence ONNX'
    PyTorch = 'Inférence PyTorch exportée'
    Dynamic = 'Délégation dynamique'
    Gradients = 'Gradients délégués (contrôle interne)'
    Hub = 'Inférence Hugging Face'
    Training = 'Entraînement ONNX'
    Lora = 'Entraînement LoRA'
}

function Add-MatrixPlan {
    param([string]$Id, [string]$Project, [string[]]$Flags, [string[]]$Required, [string[]]$Inputs = @())
    if ($plans.Count -and $plans.Id -contains $Id) { return }
    $plans.Add([pscustomobject]@{
        Id = $Id
        Project = $Project
        Flags = $Flags
        Required = $Required
        Inputs = $Inputs
        Outcome = 'Planned'
        Seconds = 0
        Observed = ''
    })
}

foreach ($target in 'Network','Personal','Mixed') {
    if ($ControlsOnly) { break }
    if ($Destination -notcontains $target) { continue }
    $scope = @()
    if ($target -ne 'Network') { $scope += '--' + $target.ToLowerInvariant() }
    foreach ($case in $workloads.Keys) {
        if ($Workload -notcontains $case) { continue }
        $id = "$target-$case"
        $common = @('--azurite', $Azurite, '--fixtures')
        switch ($case) {
            { $_ -in 'Hub','Lora' } {
                # This single native run exercises both prediction and LoRA checkpoint reuse.
                $id = "$target-Native"
                Add-MatrixPlan $id Native (@('--tensor-local',$node) + $scope) @(
                    'Native','V6',"Native-$target","LoraQuote-$target","LoraExpiry-$target","LoraRecovery-$target",
                    "Retry-Inference-$target","Retry-Train-$target","DecoderPrice-$target",'Decoder','Adapter','FrozenBase','Version-4','Version-8') @($node)
                $proof = if ($case -eq 'Hub') { 'Décodeur CPU, 1/4/4/3 processus, cache et reprise' }
                    else { 'Adaptateur CPU sur 1/2/4 processus, versions 4 et 8, base gelée et reprise après panne' }
                break
            }
            { $_ -in 'Dynamic','Gradients' } {
                $flags = $common + @($Capture,'--regions') + $scope
                $calls = if ($case -eq 'Gradients') { 3 } else { 2 }
                $required = @('Cluster','V6','DataOnly',"Branch-$calls-$target",'Region-1','Region-2')
                if ($target -ne 'Mixed') { $required += $(if ($target -eq 'Personal') { 'Owner' } else { 'Network' }) }
                else {
                    $flags += '--overlap'
                    $required += @('Owner','Network','Overlap')
                }
                if ($case -eq 'Gradients') {
                    $flags += '--gradients'
                    $required += 'Region-3'
                    $proof = 'Avant et arrière, contrôle numérique, aucun optimiseur'
                } else { $proof = 'Deux régions, branche sur le résultat, plafond des transferts' }
                if ($target -eq 'Mixed') { $proof += ', baux simultanés du demandeur et du réseau' }
                Add-MatrixPlan $id Onnx $flags $required @($Azurite,$Capture)
                break
            }
            default {
                $flags = $common + @($Fixtures) + $scope
                $required = @('Cluster','V6','DataOnly')
                if ($target -ne 'Network') { $required += 'Owner' }
                if ($target -ne 'Personal') { $required += 'Network' }
                if ($case -eq 'Training') {
                    $flags += @('--sgd','--onnx-source')
                    $model = 'paired-onnx'
                    $inputs = @($Azurite) + $training
                    $proof = 'Deux mises à jour, réduction et reprise du checkpoint'
                } else {
                    $inputs = @($Azurite) + $pairs
                    $flags += '--inference-matrix'
                    if ($case -eq 'Onnx') { $flags += '--onnx-source'; $model = 'onnx-bert' }
                    else { $model = 'portable-bert' }
                    $proof = 'BERT, sorties de référence, entrées, tenseurs et couches'
                }
                foreach ($split in 'Inputs','Tensor','Layers') {
                    $required += @("$target-$model-$split","Passed-$model-$split")
                }
                Add-MatrixPlan $id Onnx $flags $required $inputs
            }
        }
        $rows.Add([pscustomobject]@{ Case = $case; Workload = $workloads[$case]; Target = $target; Bench = $id; Proof = $proof })
    }
}
if (!$rows.Count -and !$ControlsOnly) { throw 'No selected case.' }
if (!$SkipControls) {
    if ($RegionOutputs) {
        foreach ($target in 'Network','Personal','Mixed') {
            if ($Destination -notcontains $target) { continue }
            $flags = @('--azurite',$Azurite,'--fixtures',$Capture,'--regions','--reuse-output')
            if ($target -ne 'Network') { $flags += '--' + $target.ToLowerInvariant() }
            $required = @('Cluster','V6','DataOnly','WarmSession','SessionRelease',"OutputReuse-$target")
            # One eligible PC must receive both grants. Mixed concurrency is proven separately.
            $required += $(if ($target -eq 'Network') { 'Network' } else { 'Owner' })
            Add-MatrixPlan "RegionOutput-$target" Onnx $flags $required @($Azurite,$Capture)
            $required = @('Cluster','V6','DataOnly','OutputMove',"OutputReuse-$target")
            if ($target -ne 'Personal') { $required += 'Network' }
            if ($target -ne 'Network') { $required += 'Owner' }
            Add-MatrixPlan "RegionMove-$target" Onnx ($flags + '--switch-provider') $required @($Azurite,$Capture)
        }
    }
    if ($RegionTraining) {
        foreach ($target in 'Network','Personal','Mixed') {
            if ($Destination -notcontains $target) { continue }
            $flags = @('--azurite',$Azurite,'--fixtures',$Capture,'--regions','--training','--recover')
            if ($target -ne 'Network') { $flags += '--' + $target.ToLowerInvariant() }
            $required = @('Cluster','V6','DataOnly','SgdWeights','SgdCheckpoint','SgdCpuPhases','SgdRetry',"SgdBudget-$target")
            if ($target -ne 'Personal') { $required += 'Network' }
            if ($target -ne 'Network') { $required += 'Owner' }
            Add-MatrixPlan "TrainingResume-$target" Onnx $flags $required @(
                $Azurite,$Capture,[IO.Path]::ChangeExtension($Capture,'.sha256'))
        }
    }
    if ($RegionBoundaries) {
        foreach ($target in 'Network','Personal','Mixed') {
            if ($Destination -notcontains $target) { continue }
            $flags = @('--azurite',$Azurite,'--fixtures',$Capture,'--regions')
            if ($target -ne 'Network') { $flags += '--' + $target.ToLowerInvariant() }
            $common = @('Cluster','V6','DataOnly')
            # Sequential Mixed calls may stay entirely on one side. Dynamic and Gradients
            # independently force simultaneous public and personal execution with --overlap.
            if ($target -ne 'Mixed') { $common += "Only-$target" }
            $required = $common + @('RegionGrants-3',"Wide-$target",'WideAccounting')
            Add-MatrixPlan "RegionWide-$target" Onnx ($flags + '--wide') $required @($Azurite,$Capture)
            foreach ($count in 5,14) {
                $mode = if ($count -eq 5) { 'Inference' } else { 'Training' }
                $arguments = $flags + '--eager'
                if ($count -eq 14) { $arguments += '--gradients' }
                $required = $common + @("RegionGrants-$count","Branch-$count-$target")
                $required += @(1..$count | ForEach-Object { "SingleOp-$_" })
                Add-MatrixPlan "Eager$mode-$target" Onnx $arguments $required @($Azurite,$Capture)
            }
        }
    }
    if ($RegionBoundaries -or $RegionOutputs -or $Workload -contains 'Dynamic' -or $Workload -contains 'Gradients') {
        Add-MatrixPlan Regions Dispatch @('--region-sessions') @('Hold-Network','Hold-Personal','Hold-Mixed',
            'ConfiguredQuota','Operations-Network','Operations-Personal','Operations-Mixed',
            'Capacity-Network','Capacity-Personal','Capacity-Mixed',
            'OutputLease','Retired-Network','Retired-Personal','Retired-Mixed',
            'TrainingProfiles','PhasePrices','CompilerRates','PhaseCoverage','PhaseRace','PhaseRecovery',
            'Measured-Network-forward-gpu','Measured-Network-backward-npu',
            'Measured-Personal-forward-npu','Measured-Personal-backward-gpu',
            'Measured-Mixed-forward-gpu','Measured-Mixed-backward-npu',
            'Offline-inference-Network','Offline-inference-Personal','Offline-inference-Mixed',
            'Offline-forward-Network','Offline-forward-Personal','Offline-forward-Mixed',
            'Backward-Network','Backward-Personal','Backward-Mixed','Queue','Expiry','Direct','RevokedAnswer','Cleanup')
    }
    Add-MatrixPlan Profiles Dispatch @('--device-profiles') @('Registration','Profiles','Offers','Cleanup')
    Add-MatrixPlan Phone Dispatch @('--phone-sharing') @('Phone','Cleanup')
    if ($Workload -contains 'Hub' -or $Workload -contains 'Lora') {
        # --broker includes TensorTrainingOffersAsync. Do not run --tensor-training-sql a second time.
        Add-MatrixPlan Broker Execution @('--broker') @('BrokerRecovery','BrokerFollower','BrokerDeadline','BrokerBudget',
            'StaleLoRA-Network','StaleLoRA-Personal','StaleLoRA-Mixed','Cleanup')
    }
    if ($Workload -contains 'Onnx' -or $Workload -contains 'PyTorch') {
        Add-MatrixPlan Placement Dispatch @('--automatic-onnx') @('Placement-Network','Placement-Personal','Placement-Mixed',
            'Recovered-Network','Recovered-Personal','Recovered-Mixed','Consent','Cleanup')
        Add-MatrixPlan CurrentPlacement Dispatch @('--cpu-placement') @('ProfileRevoked','Reassignment','Cleanup')
    }
    if ($Workload -contains 'Training') {
        Add-MatrixPlan Recovery Dispatch @('--sgd-plan') @('Sgd','CompilerCounters','Cleanup')
        Add-MatrixPlan Quotes Dispatch @('--training-quotes') @('Unquoted','TrainingExpiry',
            'TrainingRecovery-Network','TrainingRecovery-Personal','TrainingRecovery-Mixed','TrainingQuote','OwnCost','Cleanup')
        Add-MatrixPlan Accounting Dispatch @('--pricing-admission') @('LocalSgd','SyncSgd','Cancellation','StepAdmission','Cleanup')
    }
}
if (!$SkipControls -and $VisionFixture -and $Workload -contains 'Hub') {
    Add-MatrixPlan Vision Dispatch @('--pipelines-real',$Azurite,'--media-cluster',$VisionFixture,'text-generation','--optional-image') @(
        'Vision','Vision-Network','Vision-Personal','MixedText','Cleanup') @($Azurite,$VisionFixture)
}

$stamp = [DateTime]::UtcNow.ToString('yyyyMMddTHHmmssfffZ') + '-' + [Guid]::NewGuid().ToString('N').Substring(0,8)
$folder = [IO.Directory]::CreateDirectory("$root/output/multi-platform/K1/$stamp").FullName
Write-MatrixReport $folder $plans $rows
Write-Host "K1/$stamp   $($rows.Count) cases   $($plans.Count) bancs"
if (!$Run) { Write-Host 'Plan uniquement. Ajouter -Run pour exécuter.'; return }
$mutex = [Threading.Mutex]::new($false, 'Local\InfiniteGPU.K1.Matrix')
$locked = $false
try {
    try { $locked = $mutex.WaitOne(0) } catch [Threading.AbandonedMutexException] { $locked = $true }
    if (!$locked) { throw 'A local matrix is already running.' }
    $built = @{}
    foreach ($plan in $plans) {
        Write-Host "[$($plan.Id)]"
        $plan.Outcome = 'Running'
        Write-MatrixReport $folder $plans $rows
        $project = $plan.Project
        $dependencies = if ($project -eq 'Native') { @('Node','Native') } else { @($project) }
        $plan.Outcome = 'Blocked'
        if (@($plan.Inputs | Where-Object { $_ -ne $node -and !(Test-Path -LiteralPath $_) }).Count) {
            $plan.Observed = 'MissingFixture'
        } else {
            foreach ($dependency in $dependencies) {
                if ($built.ContainsKey($dependency)) { continue }
                if ($SkipBuild) { $built[$dependency] = $true; continue }
                $options = @('build',$projects[$dependency],'-c','Release','-m:1','--no-restore','--nologo','-v:q',
                    '--disable-build-servers','-p:BuildInParallel=false','-p:NuGetAudit=false','-p:UseSharedCompilation=false')
                if ($ArtifactsPath) { $options += @('--artifacts-path',$ArtifactsPath) }
                if ($dependency -eq 'Onnx' -and ($RegionTraining -or $RegionOutputs -or $RegionBoundaries -or $Workload -contains 'Dynamic' -or $Workload -contains 'Gradients')) {
                    $options += '-p:TestPythonRegions=true'
                    if ($RegionTraining) { $options += '-p:TestInputCapture=' + [IO.Path]::GetDirectoryName($Capture) }
                }
                if ($dependency -eq 'Dispatch' -and $plans.Id -contains 'Vision') { $options += '-p:EnableRealPipelines=true' }
                if ($dependency -eq 'Node') { $options += @('-r','win-x64') }
                $build = Invoke-MatrixProcess $root 'dotnet.exe' $options @() $WatchdogMinutes $MinimumFreeMiB
                $built[$dependency] = $build.Outcome -eq 'Passed'
                @("build=$($build.Outcome)", "markers=$($build.Observed)") |
                    Set-Content -LiteralPath "$folder/build-$dependency.log" -Encoding utf8NoBOM
            }
            $base = $projects[$project]
            $exe = Get-MatrixExecutable $root $base $ArtifactsPath
            if (@($dependencies | Where-Object { !$built[$_] }).Count) { $plan.Observed = 'BuildFailed' }
            elseif (!(Test-Path -LiteralPath $exe -PathType Leaf) -or
                ($project -eq 'Native' -and !(Test-Path -LiteralPath $node -PathType Leaf))) { $plan.Observed = 'MissingBinary' }
            else {
                $result = Invoke-MatrixProcess $root $exe $plan.Flags $plan.Required $WatchdogMinutes $MinimumFreeMiB
                $plan.Outcome = $result.Outcome
                $plan.Seconds = $result.Seconds
                $plan.Observed = $result.Observed
            }
        }
        @("bench=$($plan.Id)", "status=$($plan.Outcome)", "seconds=$($plan.Seconds)", "markers=$($plan.Observed)") |
            Set-Content -LiteralPath "$folder/$($plan.Id).log" -Encoding utf8NoBOM
        Write-Host "$($plan.Outcome) $($plan.Seconds) s"
        Write-MatrixReport $folder $plans $rows
        if ($plan.Outcome -eq 'Timeout') { break }
    }
    if (@($plans | Where-Object Outcome -ne 'Passed').Count) { throw 'Some cases are unverified. See the sanitized report.' }
}
finally {
    if ($locked) { $mutex.ReleaseMutex() }
    $mutex.Dispose()
}
