# Local distributed language checks

These integration tests start a loopback Kestrel broker and a disposable SQL Server LocalDB catalog. They use the actual worker program, independent provider cache directories, transient credentials and a synthetic ledger. Run from the repository root on Windows x64 with .NET 11, SQL Server LocalDB and PowerShell 7.4 or newer.

## Offline tensor subdivision

The local scenario generates a two-layer checkpoint and a tokenizer. A simulated HTTP repository populates each provider cache from the assigned tensor ranges. The native processes run the same batch first on one worker, twice on four workers, and then on three workers. One of those three providers reports a failure. The test verifies that the old leases cannot rejoin and that all three ranks receive fresh assignments. It also compares generated text, transfer sizes, cache reuse, position counts, calls and lease settlement. Finally, two workers train a LoRA adapter and the test compares inference on one and four workers loading that checkpoint. The temporary model, caches and SQL catalog are removed afterwards.

```powershell
dotnet build compute/InfiniteGPU.Node -c Release -r win-x64
$worker = (Resolve-Path 'compute/InfiniteGPU.Node/bin/Release/net11.0/win-x64/InfiniteGPU.Node.exe').Path
dotnet run --project tests/InfiniteGPU.ClusterTests -c Release -- --tensor-local $worker
dotnet run --project tests/InfiniteGPU.ClusterTests -c Release -- --tensor-local $worker --direct
```

The numerical checks compare each rank's private checkpoint and combined predictions with single-process execution. Run the decoder and encoder suites independently.

```powershell
dotnet run --project tests/InfiniteGPU.NativeTests -c Release -- tensor-parallel
dotnet run --project tests/InfiniteGPU.NativeTests -c Release -- tensor-sections
dotnet run --project tests/InfiniteGPU.NativeTests -c Release -- hybrid-speech-checks
```

The HTTP integration checks cover the desktop request, saved API template and Studio conversation routes on Network, Mixed and Personal targets. A single-layer BERT model must fit within a 20 MiB private checkpoint allowance on each worker. The decoder test forces a single transformer layer across two native processes. Both tests compare the results with the unpartitioned model and verify settlement. They need a local Azurite Blob installation and use synthetic credentials.

```powershell
$azurite = (Resolve-Path 'artifacts/api-test-azurite/node_modules/azurite/dist/src/blob/main.js').Path
dotnet run --project tests/InfiniteGPU.DispatchTests -c Release -p:EnableRealPipelines=true -- --pipelines-real $azurite --tensor-bert
dotnet run --project tests/InfiniteGPU.DispatchTests -c Release -p:EnableRealPipelines=true -- --pipelines-real $azurite --tensor-language
```

## Public model integration

**Downloads and resources.** The opt-in tests read public Hugging Face model artifacts for SmolLM2-135M and, for chat, its Instruct variant. Each model has approximately 269 MB of source weights. Changing stage placement may cache overlapping ranges across workers. Allow room for the native libraries, the per-provider caches and multiple worker processes. The direct transport tests run on one PC and do not measure throughput across different home networks.

```powershell
dotnet build compute/InfiniteGPU.Node -c Release -r win-x64
$worker = (Resolve-Path 'compute/InfiniteGPU.Node/bin/Release/net11.0/win-x64/InfiniteGPU.Node.exe').Path
$cache = Join-Path $env:LOCALAPPDATA 'InfiniteGPU/LocalCluster'
dotnet run --project tests/InfiniteGPU.ClusterTests -c Release -- --online-hf $worker $cache --direct
```

The standard run checks the next token, cache reuse, a three-worker LoRA run, resumption on four workers and inference from the checkpoint on two workers. Omitting `--direct` exercises the broker relay. Separate runs with `--dataset-only`, `--bad-digest` or `--batch` cover large JSONL uploads, integrity failures and ordered batches. Use a separate test directory for each simultaneous run.

## Tight disk budgets

The `--phases` check constrains both providers to 126 MiB of weight storage each. Together they cannot keep the complete 269,030,016-byte checkpoint. The check requires a two-worker plan within both quotas and the same two predicted tokens as the ordinary run. It reports cumulative weight downloads including repeat transfers. The caches can evict weights during this check, so use a separate directory.

```powershell
$small = Join-Path $env:LOCALAPPDATA 'InfiniteGPU/LocalClusterPhases'
dotnet run --project tests/InfiniteGPU.ClusterTests -c Release -- --online-hf $worker $small --direct --phases
```

The `--late` scenario requests two participants before the second provider comes online. It checks that the waiting task is reassigned to both providers when sufficient capacity appears.

## OpenAI SDK and token accounting

Install Python in addition to the tools above. The Python process receives a synthetic local key on standard input and validates the loopback destination before making a request. No OpenAI service account is required.

```powershell
$venv = Join-Path $env:LOCALAPPDATA 'InfiniteGPU/LocalSdk'
python -m venv $venv
$python = Join-Path $venv 'Scripts/python.exe'
& $python -m pip install 'openai==2.54.0'
dotnet run --project tests/InfiniteGPU.ClusterTests -c Release -- --online-hf $worker $cache --direct --openai-sdk $python --chat
```

[The client](openai_client.py) verifies a streamed completion, an idempotent retry, an ordered batch and two chat responses. [The coordinator](ClusterScenario.Sdk.cs) verifies distinct processes, direct paths, the real model's end token and the absence of an extra forward pass after termination. [The ledger check](SdkLedger.cs) requires four tasks for four distinct submissions, twelve released stages and exactly one payment pair per billable stage. Rates can round to zero for short operations.

## DirectX

Add `--gpu` on an eligible Windows DirectX adapter to require real projections on the designated GPU participant. The fixture advertises 672 MiB for the model within a 768 MiB process. The remaining 96 MiB cover the driver and staging buffers. The separate `--tight-gpu` test uses a 768 MiB offer and two 216 MiB offers and checks a deliberately uneven 28/1/1 split.

```powershell
dotnet run --project tests/InfiniteGPU.ClusterTests -c Release -- --online-hf $worker $cache --direct --gpu
dotnet run --project tests/InfiniteGPU.ClusterTests -c Release -- --online-hf $worker $cache --direct --tight-gpu
```

For production language jobs the CPU stage remains valid when optional GPU offload does not fit the remaining budget or fails calibration. A passing GPU-specific run reports nonzero DirectX calls. The four-worker training check also requires actual backward projections.
