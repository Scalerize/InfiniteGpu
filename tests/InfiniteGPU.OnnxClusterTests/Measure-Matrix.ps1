[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('personal','mixed','network')][string]$Mode,
    [Parameter(Mandatory)][ValidateSet('sgd-onnx','sgd-transformers','infer-simple','infer-onnx','infer-portable',
        'strategies-onnx','strategies-portable','adaptive-onnx','adaptive-portable',
        'queued-onnx','queued-portable','collectives','shared-inputs','sgd-shared','sgd-shared-scalar',
        'temporal','chamfer','volume','quantized','recurrence','recurrence-migration','generation-causal','generation-seq2seq',
        'generation-image','generation-audio','quantized-packed','quantized-packed-cpu',
        'sgd-micro-onnx','sgd-micro-transformers','sgd-micro-shared',
        'sgd-frozen-module','sgd-frozen-module-mse','sgd-frozen-tokens','sgd-frozen-diffusers',
        'sgd-micro-shared-scalar','sgd-frozen-text','sgd-frozen-peft','sgd-frozen-half',
        'sgd-frozen-bfloat','sgd-frozen-explicit','sgd-frozen-scalar')][string]$Case,
    [Parameter(Mandatory)][string]$Fixtures,
    [Parameter(Mandatory)][string]$Azurite,
    [Parameter(Mandatory)][string]$Reports,
    [switch]$ComputeOnly
)

$ErrorActionPreference = 'Stop'
if (-not $IsWindows) { throw 'The cluster test requires Windows and LocalDB.' }
$null = New-Item -ItemType Directory -Force -Path $Reports
$report = Join-Path (Resolve-Path -LiteralPath $Reports) "$Mode-$Case.log"
$directory = if ($ComputeOnly) { 'native/net11.0' } else { 'net11.0' }
$executable = Join-Path $PSScriptRoot "bin/Release/$directory/InfiniteGPU.OnnxClusterTests.exe"
$start = [Diagnostics.ProcessStartInfo]::new((Resolve-Path -LiteralPath $executable).Path)
$start.UseShellExecute = $false
$start.CreateNoWindow = $true
$start.RedirectStandardOutput = $true
$start.RedirectStandardError = $true
$start.Environment['DOTNET_PROCESSOR_COUNT'] = '2'
$start.Environment['DOTNET_GCConserveMemory'] = '9'
if ($ComputeOnly) { $start.ArgumentList.Add('--compute-only') }
foreach ($value in @('--azurite',(Resolve-Path -LiteralPath $Azurite).Path,
    '--fixtures',(Resolve-Path -LiteralPath $Fixtures).Path)) { $start.ArgumentList.Add($value) }
if ($Case.StartsWith('sgd-')) { $start.ArgumentList.Add('--sgd') }
else { $start.ArgumentList.Add('--inference-matrix') }
if ($Case.EndsWith('-onnx')) { $start.ArgumentList.Add('--onnx-source') }
if ($Case.StartsWith('strategies-')) { $start.ArgumentList.Add('--strategies') }
if ($Case.StartsWith('adaptive-') -or $Case.StartsWith('queued-')) { $start.ArgumentList.Add('--adaptive') }
if ($Case.StartsWith('queued-')) { $start.ArgumentList.Add('--queued') }
if ($Case -eq 'infer-simple') { $start.ArgumentList.Add('--simple') }
if ($Case -eq 'collectives') { $start.ArgumentList.Add('--collectives') }
if ($Case -in @('temporal','chamfer','volume','quantized','quantized-packed','quantized-packed-cpu','recurrence','recurrence-migration') -or
    $Case.StartsWith('generation-')) {
    $start.ArgumentList.Add("--$Case")
}
if ($Case -eq 'shared-inputs' -or $Case -match '^sgd-(micro-)?shared') { $start.ArgumentList.Add('--shared-inputs') }
if ($Case.EndsWith('-shared-scalar')) { $start.ArgumentList.Add('--loss') }
if ($Case.StartsWith('sgd-micro-')) { $start.ArgumentList.Add('--micro') }
if ($Case.StartsWith('sgd-frozen-')) { $start.ArgumentList.Add('--' + $Case.Substring(4)) }
if ($Mode -ne 'network') { $start.ArgumentList.Add("--$Mode") }

# Sample this test's API, request client, Azurite, providers and isolated workers.
# SQL Server LocalDB can be shared by other applications, so it is excluded.
$filter = "Name='InfiniteGPU.OnnxClusterTests.exe' OR Name='node.exe' OR Name LIKE 'python%.exe' OR Name='py.exe' OR " +
    "Name='pyw.exe' OR Name='cmd.exe' OR Name='powershell.exe' OR Name='pwsh.exe' OR Name='dotnet.exe' OR " +
    "Name='InfiniteGPU.Training.Worker.exe' OR Name='InfiniteGPU.Inference.Worker.exe'"
$timer = [Diagnostics.Stopwatch]::StartNew()
$minAvailable = [long](Get-CimInstance -ClassName Win32_OperatingSystem -Property FreePhysicalMemory).FreePhysicalMemory
$process = [Diagnostics.Process]::Start($start)
try {
    $stdout = $process.StandardOutput.ReadToEndAsync()
    $stderr = $process.StandardError.ReadToEndAsync()
    $peakWorking = 0L
    $peakPrivate = 0L
    $samples = 0
    $interpreters = 0
    $workers = 0
    while (-not $process.WaitForExit(750)) {
        $rows = Get-CimInstance -ClassName Win32_Process -Filter $filter -Property ProcessId,ParentProcessId,WorkingSetSize,PrivatePageCount,Name
        $ids = [Collections.Generic.HashSet[int]]::new()
        $null = $ids.Add($process.Id)
        do {
            $known = $ids.Count
            foreach ($row in $rows) {
                if ($ids.Contains($row.ParentProcessId)) { $null = $ids.Add($row.ProcessId) }
            }
        } while ($known -lt $ids.Count)
        $working = 0L
        $private = 0L
        $children = 0
        foreach ($row in $rows) {
            if ($ids.Contains($row.ProcessId)) {
                $working += [long]$row.WorkingSetSize
                $private += [long]$row.PrivatePageCount
                if ($row.Name.EndsWith('.Worker.exe')) { $children++ }
                if ($row.Name -match '^(pyw?|python.*)\.exe$') { $interpreters++ }
            }
        }
        $samples++
        $available = [long](Get-CimInstance -ClassName Win32_OperatingSystem -Property FreePhysicalMemory).FreePhysicalMemory
        $minAvailable = [Math]::Min($minAvailable,$available)
        $peakWorking = [Math]::Max($peakWorking, $working)
        $peakPrivate = [Math]::Max($peakPrivate, $private)
        $workers = [Math]::Max($children, $workers)
    }
    $process.WaitForExit()
    $lines = @("Mode=$Mode case=$Case date=$([DateTime]::UtcNow.ToString('O'))")
    foreach ($channel in @($stdout,$stderr)) {
        foreach ($line in ($channel.GetAwaiter().GetResult() -split '\r?\n')) {
            if ($line -match '^(Lease (progress|submission) failed \((result-rejected|lease-ended|SQL -?[0-9]{1,10}|cancelled|[A-Za-z0-9]{1,64}Exception)\)\.$|Ready:|Submitted |Verified |PASS |Working set|PID |PC |SignalR server |Request rejected |Unhandled exception\.|Batch [0-9]|Provider [0-9]+: Worker failure|   at InfiniteGPU\.)' -and
                $line -notmatch 'https?://|Bearer|Ticket=|Sig=|Key=|Token=|Password|Authorization|SharedAccess|AccountKey|[?&](se|sv)=') {
                $limit = if ($line.StartsWith('PC rank=')) { 1024 } else { 400 }
                $lines += $line.Substring(0,[Math]::Min($limit,$line.Length))
            }
        }
    }
    $lines += "Verified process samples, total=$samples, python=$interpreters."
    $lines += "Verified host memory, minimumAvailableKiB=$minAvailable."
    $lines += "Samples=$samples maxWorkers=$workers peakWorkingBytes=$peakWorking peakPrivateBytes=$peakPrivate elapsedMs=$($timer.ElapsedMilliseconds) exit=$($process.ExitCode)"
    Set-Content -LiteralPath $report -Value $lines -Encoding utf8
    $lines
    if ($process.ExitCode -ne 0) { throw "Cluster case $Mode/$Case failed." }
    if ($samples -lt 1 -or $interpreters -ne 0) { throw "A native compute cluster must run without a Python process." }
}
finally { $process.Dispose() }
