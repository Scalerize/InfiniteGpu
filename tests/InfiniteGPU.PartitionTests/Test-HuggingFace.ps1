[CmdletBinding()]
param(
    [string] $Cache = (Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'InfiniteGPU/PartitionTests'),
    [switch] $DirectML,
    [switch] $Benchmark
)

# Downloads data files only. Revisions and SHA-256 values are pinned.
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$null = New-Item -ItemType Directory -Force -Path $Cache
$fixtures = @(
    @{
        File = 'minilm.onnx'
        Source = 'https://huggingface.co/Xenova/all-MiniLM-L6-v2/resolve/751bff37182d3f1213fa05d7196b954e230abad9/onnx/model_quantized.onnx'
        Hash = 'afdb6f1a0e45b715d0bb9b11772f032c399babd23bfc31fed1c170afc848bdb1'
    },
    @{
        File = 'minilm-tokenizer.json'
        Source = 'https://huggingface.co/Xenova/all-MiniLM-L6-v2/resolve/751bff37182d3f1213fa05d7196b954e230abad9/tokenizer.json'
        Hash = 'da0e79933b9ed51798a3ae27893d3c5fa4a201126cef75586296df9b4d2c62a0'
    },
    @{
        File = 'tinystories.onnx'
        Source = 'https://huggingface.co/onnx-community/TinyStories-1M-ONNX/resolve/b873615e9ceb8f2cdb6c14a90641c99052fa4a7f/onnx/model.onnx'
        Hash = '593db3ed55fb5afe4bd6549c9c0cc210f34706451cfe4638c707875d570b4eb3'
    },
    @{
        File = 'bert.onnx'
        Source = 'https://huggingface.co/optimum-intel-internal-testing/tiny-random-bert/resolve/8301186e0724d418a8d4f5eb17011c9226f5b766/onnx/model.onnx'
        Hash = '083459756ab4f6e37a2ebbd0c9ab4cebbda7638d2015958dd2a7ac9047588f93'
    },
    @{
        File = 'tokenizer.json'
        Source = 'https://huggingface.co/onnx-community/TinyStories-1M-ONNX/resolve/b873615e9ceb8f2cdb6c14a90641c99052fa4a7f/tokenizer.json'
        Hash = '1fe93b6152957cf9cfd6d89002467f789ce8b3f3e000b3a2edf27c808ddd0b9e'
    }
)
foreach ($fixture in $fixtures) {
    $file = Join-Path $Cache $fixture.File
    if (!(Test-Path -LiteralPath $file)) {
        Invoke-WebRequest -Uri $fixture.Source -OutFile $file -TimeoutSec 120
    }
    if ((Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash -ine $fixture.Hash) {
        throw "Checksum mismatch in $file"
    }
}

$previous = $env:INFINITEGPU_ONNX_FIXTURES
$previousMeasure = $env:INFINITEGPU_ONNX_BENCHMARK
try {
    $env:INFINITEGPU_ONNX_FIXTURES = (Resolve-Path -LiteralPath $Cache).Path
    if ($Benchmark) { $env:INFINITEGPU_ONNX_BENCHMARK = '1' }
    $gpu = $DirectML.IsPresent.ToString().ToLowerInvariant()
    dotnet test $PSScriptRoot -c Release -m:1 --nologo "-p:EnableDirectML=$gpu" --logger "console;verbosity=detailed"
    if ($LASTEXITCODE -ne 0) { throw 'ONNX test failure' }
} finally {
    $env:INFINITEGPU_ONNX_FIXTURES = $previous
    $env:INFINITEGPU_ONNX_BENCHMARK = $previousMeasure
}
