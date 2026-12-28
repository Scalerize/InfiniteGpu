# Called by the ephemeral verification process, never by the desktop application.
# Run a locally generated MatMul through the exact published pipe client and child.
param(
    [Parameter(Mandatory)][System.Reflection.Assembly] $Assembly,
    [Parameter(Mandatory)][System.Reflection.Assembly] $Admission,
    [Parameter(Mandatory)][object] $Adapter,
    [Parameter(Mandatory)][string] $Directory,
    [string] $BertPath
)
$ErrorActionPreference = 'Stop'
$flags = [System.Reflection.BindingFlags]'Static,NonPublic,Public'
$instance = [System.Reflection.BindingFlags]'Instance,NonPublic,Public'
$ns = 'InfiniteGPU.Desktop.Services'
$worker = $Assembly.GetType("$ns.Isolation.InferenceProcess", $true)
$device = $Admission.GetType("$ns.Isolation.WorkerDevice", $true)
$kind = $Admission.GetType("$ns.Isolation.DeviceKind", $true)
$budget = $Admission.GetType("$ns.Isolation.InferenceBudget", $true)
$model = $Admission.GetType("$ns.Inference.InferenceDevices", $true).GetMethod('ProbeModel', $flags).Invoke($null, @([int]2))
$codec = $Admission.GetType('InfiniteGPU.Runtime.OnnxRuntime.Admission.TensorCodec', $true)
$values = [float[]]@(1, 2, 3, 4)
$encoded = $codec.GetMethod('Encode', $flags).Invoke($null, @($values, [int[]]@(2, 2), [int]1024))
$feeds = [System.Collections.Generic.List[Microsoft.ML.OnnxRuntime.NamedOnnxValue]]::new()
$feeds.Add($codec.GetMethod('DecodeOwned', $flags).Invoke($null, @('x', $encoded)))
$quota = [Activator]::CreateInstance($budget, @([long]64MB, [int]8MB, [long]1GB))
$gpu = [Activator]::CreateInstance($device, @([Enum]::Parse($kind, 'Gpu'), $true, [int]$Adapter.Index,
        [long]$Adapter.Luid, [uint32]$Adapter.VendorId, [uint32]0, $null, [int]2, $null))
$cpu = $device.GetField('Cpu', $flags).GetValue($null)
if ($BertPath) {
    $bert = & (Join-Path $PSScriptRoot 'Test-PublishedBert.ps1') -Assembly $Admission -ModelPath $BertPath
    # Deliberately favor the real GPU to exercise strict graph admission and automatic recovery.
    # These are test costs only. Selection on a client uses measured local rates.
    $rateType = $Admission.GetType("$ns.Isolation.AutomaticRates", $true)
    $rates = [Activator]::CreateInstance($rateType, @([double]0.00001, [double]100, [double]0, [uint32]0, $null))
    $automatic = [Activator]::CreateInstance($device, @([Enum]::Parse($kind, 'Automatic'), $false, [int]$Adapter.Index,
        [long]$Adapter.Luid, [uint32]$Adapter.VendorId, [uint32]0, $null, [int]2, $rates))
    $strictRejected = $false
}

function Assert-InfiniteBertResult($Inference, [string] $Expected, $Reference) {
    $data = $Inference.Outputs[0]
    if ($Inference.Device -ine $Expected -or $Inference.Outputs.Count -ne 1 -or
        $data.Name -ne 'last_hidden_state' -or ($data.Dimensions -join ',') -ne '1,6,32' -or
        $data.Data.Length -ne 192 -or $Inference.Attempts.Count -lt 1 -or
        $Inference.Attempts[$Inference.Attempts.Count - 1].Observed.Processor.ToString() -ine $Expected -or
        $Inference.Attempts[$Inference.Attempts.Count - 1].Outcome.ToString() -ne 'Executed') {
        throw 'Unexpected isolated BERT output or provider.'
    }
    $maximum = 0.0
    for ($i = 0; $i -lt $data.Data.Length; $i++) {
        $element = [double]$data.Data[$i]
        if (![double]::IsFinite($element)) { throw "Non-finite BERT value at $i." }
        if ($null -eq $Reference) { continue }
        $delta = [Math]::Abs([double]$Reference[$i] - $element)
        if (![double]::IsFinite($delta) -or $delta -gt 1e-4 * [Math]::Max(1.0, [Math]::Abs([double]$Reference[$i]))) {
            throw "BERT output differs at element $i."
        }
        $maximum = [Math]::Max($maximum, $delta)
    }
    Write-Output "AppContainer BERT verified on $Expected, $($data.Data.Length) values, max absolute error $maximum."
}

# AppContext would otherwise resolve the worker relative to pwsh.exe.
$previous = [AppContext]::GetData('APP_CONTEXT_BASE_DIRECTORY')
try {
    [AppContext]::SetData('APP_CONTEXT_BASE_DIRECTORY', $Directory)
    foreach ($target in @($cpu, $gpu)) {
        $process = [Activator]::CreateInstance($worker, $instance, $null, @($target, $quota), $null)
        try {
            $temp = $worker.GetProperty('TempDirectory', $instance).GetValue($process)
            if (![IO.Directory]::Exists($temp) -or [IO.Path]::TrimEndingDirectorySeparator($temp) -ieq
                [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetTempPath())) {
                throw 'Expected a separate AppContainer temporary directory.'
            }
            $parameters = @($model, $feeds, [TimeSpan]::FromSeconds(45), [Threading.CancellationToken]::None, $null)
            $pending = $worker.GetMethod('ExecuteAsync', $instance).Invoke($process, $parameters)
            $result = $pending.GetAwaiter().GetResult()
            if ($result.Device -ine $target.Kind.ToString() -or $result.Outputs.Count -ne 1 -or
                $result.Attempts.Count -ne 1 -or $result.Attempts[0].Observed.Processor.ToString() -ine $result.Device -or
                $result.Attempts[0].InputBytes -ne 16 -or $result.Attempts[0].OutputBytes -ne 16 -or
                ($result.Outputs[0].Data -join ',') -ne '7,10,15,22') {
                throw 'Unexpected result or provider in the isolated ONNX runtime.'
            }
            if ($BertPath) {
                # Replace the synthetic graph inside the same AppContainer, disposing the old native session.
                $parameters = @($bert.Model, $bert.Feeds, [TimeSpan]::FromSeconds(45), [Threading.CancellationToken]::None, $quota)
                $pending = $worker.GetMethod('ExecuteAsync', $instance).Invoke($process, $parameters)
                try {
                    $inference = $pending.GetAwaiter().GetResult()
                } catch {
                    $cause = $_.Exception.GetBaseException()
                    if ($target.Kind.ToString() -ne 'Gpu' -or $cause -isnot [System.NotSupportedException] -or
                        $cause.Message -cne 'The graph could not be verified on the reserved accelerator.') { throw }
                    $strictRejected = $true
                    Write-Output 'Strict GPU admission refused the complete BERT graph. Checking automatic placement next.'
                }
                if (!$strictRejected) {
                    if ($inference.Attempts.Count -ne 1) { throw 'A strict target must never change providers.' }
                    if ($target.Kind.ToString() -eq 'Cpu') {
                        Assert-InfiniteBertResult $inference 'Cpu' $null
                        $reference = $inference.Outputs[0].Data
                    } else { Assert-InfiniteBertResult $inference 'Gpu' $reference }
                }
            }
        } finally { $process.Dispose() }
        if ([IO.Directory]::Exists($temp)) { throw 'Worker temporary storage was not removed.' }
        Write-Output "Published ONNX worker verified in AppContainer on $($result.Device)."
    }
    if ($BertPath) {
        $process = [Activator]::CreateInstance($worker, $instance, $null, @($automatic, $quota), $null)
        try {
            $temp = $worker.GetProperty('TempDirectory', $instance).GetValue($process)
            $parameters = @($bert.Model, $bert.Feeds, [TimeSpan]::FromSeconds(45), [Threading.CancellationToken]::None, $null)
            $pending = $worker.GetMethod('ExecuteAsync', $instance).Invoke($process, $parameters)
            $automaticResult = $pending.GetAwaiter().GetResult()
            $attempts = $automaticResult.Attempts
            if ($attempts.Count -lt 1 -or $attempts[0].Planned.Processor.ToString() -ne 'Gpu') {
                throw 'Expected an automatic DirectML attempt.'
            }
            if ($strictRejected) {
                if ($attempts.Count -ne 2 -or $attempts[0].Observed.Processor.ToString() -ne 'Unverified' -or
                    $attempts[0].Outcome.ToString() -notin @('CompilationUnavailable', 'PlacementNotVerified') -or
                    $attempts[1].Planned.Processor.ToString() -ne 'Cpu') {
                    throw 'Unexpected attempt history after strict BERT rejection.'
                }
                Write-Output "BERT automatic recovery after $($attempts[0].Outcome)."
                Assert-InfiniteBertResult $automaticResult 'Cpu' $reference
            } else {
                if ($attempts.Count -ne 1) { throw 'Automatic placement changed a verified GPU plan.' }
                Assert-InfiniteBertResult $automaticResult 'Gpu' $reference
            }
        } finally { $process.Dispose() }
        if ([IO.Directory]::Exists($temp)) { throw 'Automatic worker temporary storage was not removed.' }
    }
} finally {
    [AppContext]::SetData('APP_CONTEXT_BASE_DIRECTORY', $previous)
}
