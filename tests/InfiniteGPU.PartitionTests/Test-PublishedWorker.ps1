# Called by the ephemeral verification process, never by the desktop application.
# Run a locally generated MatMul through the exact published pipe client and child.
param(
    [Parameter(Mandatory)][System.Reflection.Assembly] $Assembly,
    [Parameter(Mandatory)][object] $Adapter,
    [Parameter(Mandatory)][string] $Directory,
    [string] $BertPath
)
$ErrorActionPreference = 'Stop'
$flags = [System.Reflection.BindingFlags]'Static,NonPublic,Public'
$instance = [System.Reflection.BindingFlags]'Instance,NonPublic,Public'
$ns = 'InfiniteGPU.Desktop.Services'
$worker = $Assembly.GetType("$ns.Isolation.InferenceProcess", $true)
$device = $Assembly.GetType("$ns.Isolation.WorkerDevice", $true)
$kind = $Assembly.GetType("$ns.Isolation.DeviceKind", $true)
$budget = $Assembly.GetType("$ns.Isolation.InferenceBudget", $true)
$model = $Assembly.GetType("$ns.Inference.InferenceDevices", $true).GetMethod('ProbeModel', $flags).Invoke($null, @([int]2))
$codec = $Assembly.GetType("$ns.Inference.TensorCodec", $true)
$values = [float[]]@(1, 2, 3, 4)
$encoded = $codec.GetMethod('Encode', $flags).Invoke($null, @($values, [int[]]@(2, 2), [int]1024))
$feeds = [System.Collections.Generic.List[Microsoft.ML.OnnxRuntime.NamedOnnxValue]]::new()
$feeds.Add($codec.GetMethod('DecodeOwned', $flags).Invoke($null, @('x', $encoded)))
$quota = [Activator]::CreateInstance($budget, @([long]64MB, [int]8MB, [long]1GB))
$gpu = [Activator]::CreateInstance($device, @([Enum]::Parse($kind, 'Gpu'), $true, [int]$Adapter.Index,
        [long]$Adapter.Luid, [uint32]$Adapter.VendorId, [uint32]0, $null))
$cpu = $device.GetField('Cpu', $flags).GetValue($null)
if ($BertPath) {
    $bert = & (Join-Path $PSScriptRoot 'Test-PublishedBert.ps1') -Assembly $Assembly -ModelPath $BertPath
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
                ($result.Outputs[0].Data -join ',') -ne '7,10,15,22') {
                throw 'Unexpected result or provider in the isolated ONNX runtime.'
            }
            if ($BertPath) {
                # Replace the synthetic graph inside the same AppContainer, disposing the old native session.
                $parameters = @($bert.Model, $bert.Feeds, [TimeSpan]::FromSeconds(45), [Threading.CancellationToken]::None, $quota)
                $pending = $worker.GetMethod('ExecuteAsync', $instance).Invoke($process, $parameters)
                $inference = $pending.GetAwaiter().GetResult()
                $data = $inference.Outputs[0]
                if ($inference.Device -ine $target.Kind.ToString() -or $inference.Outputs.Count -ne 1 -or
                    $data.Name -ne 'last_hidden_state' -or ($data.Dimensions -join ',') -ne '1,6,32' -or
                    $data.Data.Length -ne 192) { throw 'Unexpected isolated BERT output or provider.' }
                if ($inference.Device -eq 'cpu') { $reference = $data.Data }
                else {
                    $maximum = 0.0
                    for ($i = 0; $i -lt $reference.Length; $i++) {
                        $delta = [Math]::Abs([double]$reference[$i] - [double]$data.Data[$i])
                        if (![double]::IsFinite($delta) -or $delta -gt 1e-4 * [Math]::Max(1.0, [Math]::Abs([double]$reference[$i]))) {
                            throw "BERT output differs at element $i."
                        }
                        $maximum = [Math]::Max($maximum, $delta)
                    }
                    Write-Output "AppContainer BERT verified on CPU and DirectML, $($reference.Length) outputs, max absolute error $maximum."
                }
            }
        } finally { $process.Dispose() }
        if ([IO.Directory]::Exists($temp)) { throw 'Worker temporary storage was not removed.' }
        Write-Output "Published ONNX worker verified in AppContainer on $($result.Device)."
    }
} finally {
    [AppContext]::SetData('APP_CONTEXT_BASE_DIRECTORY', $previous)
}
