# Prepare the pinned fixture for Test-PublishedWorker.ps1. Execution only happens in the isolated worker.
param(
    [Parameter(Mandatory)][System.Reflection.Assembly] $Assembly,
    [Parameter(Mandatory)][string] $ModelPath
)
$ErrorActionPreference = 'Stop'
if ((Get-Item -LiteralPath $ModelPath).Length -ne 449599) { throw 'Unexpected BERT model size.' }
$model = [IO.File]::ReadAllBytes($ModelPath)
$digest = [Convert]::ToHexString([System.Security.Cryptography.SHA256]::HashData($model))
if ($digest -ne '083459756ab4f6e37a2ebbd0c9ab4cebbda7638d2015958dd2a7ac9047588f93') {
    throw 'Unexpected BERT model digest.'
}

$flags = [System.Reflection.BindingFlags]'Static,NonPublic,Public'
$ns = 'InfiniteGPU.Runtime.OnnxRuntime.Admission'
$codec = $Assembly.GetType("$ns.TensorCodec", $true)
$feeds = [System.Collections.Generic.List[Microsoft.ML.OnnxRuntime.NamedOnnxValue]]::new()
$rows = [ordered]@{
    input_ids = [long[]]@(2, 34, 52, 17, 66, 3)
    attention_mask = [long[]]@(1, 1, 1, 1, 1, 1)
    token_type_ids = [long[]]::new(6)
}
foreach ($key in $rows.Keys) {
    $values = $rows[$key]
    $encoded = $codec.GetMethod('Encode', $flags).Invoke($null, @($values, [int[]]@(1, 6), [int]1024))
    $feeds.Add($codec.GetMethod('DecodeOwned', $flags).Invoke($null, @($key, $encoded)))
}

[pscustomobject]@{ Model = $model; Feeds = $feeds }
