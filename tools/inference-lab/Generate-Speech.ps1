# Recreate the offline English WAV fixture with the installed C# worker and a local checkpoint.
[CmdletBinding()]
param(
    [Parameter(Mandatory, Position = 0)] [string] $OutputFile,
    [string] $ModelDirectory = (Join-Path $PSScriptRoot '../../artifacts/hf/models/kakao-enterprise_vits-ljs/3bcb8321394f671bd948ebf0d086d694dda95464')
)
$ErrorActionPreference = 'Stop'
if ([IO.Path]::GetExtension($OutputFile) -ne '.wav' -or (Test-Path -LiteralPath $OutputFile)) {
    throw 'Choose a new WAV file.'
}
$model = (Resolve-Path -LiteralPath $ModelDirectory).Path
$target = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputFile)
$project = Join-Path $PSScriptRoot '../../tests/InfiniteGPU.SandboxTests'
dotnet run --project $project -c Release -- --pipeline $model text-to-audio $target
if ($LASTEXITCODE -ne 0) { throw 'The offline fixture failed validation.' }
