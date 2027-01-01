# InfiniteGPU

## Client-side tools and MCP

Use **Settings → Tools on this device** to add your own Exa or Brave Search key or connect an HTTPS MCP server. Choose the tools when creating a Studio with a supported chat model, then enable them for a message. The requesting device executes the calls. Its search provider can bill its own account. InfiniteGPU charges only for inference according to the selected destination, with a separate ceiling for each step.

Connect your agent to `https://api.infinite-gpu.scalerize.fr/mcp` over Streamable HTTP using an InfiniteGPU API key as a Bearer token. The [MCP guide](backend/InfiniteGPU.Backend/Features/Mcp/README.md) lists supported operations and shows how to verify access without starting a job.

For code, start with the [tool protocol and examples](clients/README.md), the [.NET client](clients/dotnet/README.md) or the [Python client](clients/python/README.md). The [device guide](shared/InfiniteGPU.Tools/README.fr.md) covers local execution, sandbox limits and credentials.

<img width="1907" height="1090" alt="InfiniteGPU" src="https://github.com/user-attachments/assets/0e169d5f-3a19-43ed-93e6-607a1f1d12b6" />

InfiniteGPU runs inference and training on Windows computers that opt in to share resources. Requesters submit work from the desktop app or API. Providers choose whether to share a device and whether to allow direct connections. A .NET service schedules work, tracks progress and settles completed tasks in USD.

[Download for Windows](https://www.infinite-gpu.scalerize.fr/) · [API guide](https://www.infinite-gpu.scalerize.fr/public-inference-api.html) · [Windows packaging](desktop/InfiniteGPU.Installer/README.fr.md)

## Generate text

In **API access → API keys**, create a key with **Templates and direct inference** permissions. Save the secret when it appears. Install the Python `openai` package and set `INFINITEGPU_API_KEY` in a server-side environment. This example submits real work to the marketplace and requires a funded account. The local test options below use disposable accounts.

```python
import os
from openai import OpenAI

client = OpenAI(
    api_key=os.environ["INFINITEGPU_API_KEY"],
    base_url="https://api.infinite-gpu.scalerize.fr/v1",
)
result = client.completions.create(
    model="HuggingFaceTB/SmolLM2-135M",
    prompt="Water freezes at zero degrees",
    temperature=0,
    max_tokens=1,
    extra_body={"worker_count": 3},
)
print(result.choices[0].text)  # " Celsius"
```

Omit `worker_count` to let the scheduler choose. Each accepted generation creates one task, including a batch. To retry the same operation, use the same `Idempotency-Key` and request body. Streams and ordinary JSON responses report the same task and token usage. A model terminator ends the sequence and counts toward usage without appearing in the returned text. Stop strings, token limits and context limits can end a sequence earlier.

The compatible endpoints are `GET /v1/models`, `POST /v1/completions` and `POST /v1/chat/completions`, with status and cancellation routes for long jobs.

## Reuse a Hugging Face or ONNX model

In **Requests**, enter a repository ID and choose an operation. For example, `Wan-AI/Wan2.2-TI2V-5B` offers text-to-video and image-to-video. A repository with multiple weight files, graphs or components may require an explicit choice. Review the selected revision, inputs, destination and maximum cost before submitting.

For a new architecture, supply an ONNX graph or a PyTorch module. The Windows installer includes the [sender bridge](tools/model_bridge/README.md) and native workers. In Desktop 2.0, choose the request type and destination, then select **Python / PyTorch**. At **Model**, select `model.py`, `request.json` and optional `state.safetensors`. Provide tensors at **Inputs** as NPY files or supported JSON values. For training, supply the dataset at **Data**.

For interactive inference, Python stays on the sender and delegates supported operations during execution. Workers receive graph stages or native operations. Saved request templates and studios require an exportable graph. Their inputs can be supplied on each call or fixed in the definition when supported.

For repeated requests, publish a template in **API access** and assign it to a key. For example, a captioning template can take a different batch of product photos on every call. Use **Assigned templates** permissions to limit a key to its published templates.

1. Read the input and output definitions with `GET /v1/templates/{id}`.
2. Request a price with `POST /v1/templates/{id}/quotes`. Send the quoted inputs and quote ID to `POST /v1/templates/{id}/runs`.
3. Follow the task with `GET /v1/runs/{taskId}`. Append `/topology` for the worker graph or `/receipt` for the final charge.

With a key that allows direct requests, inspect a model at `POST /v1/models/inspect`. Use `POST /v1/tasks/plan` for a language plan, `POST /v1/tasks/training/quote` for the training quote, `POST /v1/tasks/upload-url` for an input file and `POST /v1/tasks/create` to submit the task. Direct requests by key run on the network. Select **My PCs** or **Mixed** in the Windows app to include your own PCs.

The previous ONNX `/api/inference` routes have been retired. Existing definitions were migrated to templates. The [API guide](https://www.infinite-gpu.scalerize.fr/public-inference-api.html) includes cURL, Python and .NET examples for templates, direct runs and file uploads.

## Execution

| Workload | How the work is divided | Execution and recovery |
| --- | --- | --- |
| Mixed execution | Select **Mixed** to use your PCs alongside the InfiniteGPU network. | The full network maximum is reserved. Only the share delivered by other accounts is billed. If your PCs are unavailable, the network can run the entire request. |
| Inference on your own PCs | Select **My PCs** to split a supported model across Windows PCs signed in to the same account. | There’s no compute charge. Public sharing can stay off, and requests wait for your PCs instead of switching to the paid network. |
| Hugging Face pipelines | Split compatible encoders, image and video blocks, speech networks and decoders into consecutive stages. A large transformer block can use several stages for its attention heads and intermediate channels. | The host inspects a pinned revision and selects the weights for each assignment. A PC can run several stages in sequence. |
| Native language inference | Distribute contiguous layers or split the same layer across PCs by attention heads, intermediate channels and output vocabulary. | The first PC combines partial results. Stages retain attention caches or recurrent state between chunks. Compatible decoders can stream frozen weights in phases. Suitable matrix operations can run on a DirectX GPU. |
| Language training | Train low-rank adapters on supported projections. The base weights stay frozen. The planner budgets for gradients, optimizer state, activation checkpoints and any weight replays. | Forward activations and reverse gradients cross stage boundaries. A complete versioned checkpoint can resume with a different number of workers. |
| ONNX inference | A provider can divide a graph into stages and batches, including fragments of a single supported operator. | The workers run and combine the fragments with ONNX Runtime. Pinned external weights can be read by HTTP range. The Windows worker runs in an AppContainer. |
| ONNX training | Training artifacts, input samples and labels are assigned to workers. Synchronous rounds wait for the required participants. | The coordinator validates the results before a reduced checkpoint advances the round. |

A Hugging Face repository needs a usable model description and the weights for the selected operation. The inspector binds tensor names, shapes, layouts, processors and configuration data to the selected program. Supported representations include SafeTensors, GGUF, plain PyTorch tensor dictionaries in ZIP and legacy streams, and compatible Flax and Keras checkpoints. Format support alone does not imply support for every architecture, quantization method or task. For example, an FP8 checkpoint needs its corresponding scale layout. The selector can ask for the base model of an adapter, a compatible component or the program that defines the operation. The native execution path checks operator versions and hardware before placement.

A model may exceed the combined memory of the participating PCs. The scheduler first looks for a plan that keeps weights available. Where supported, it can reuse a worker for later stages or load another part of a frozen weight file between operations. Replaying weights costs extra transfers and time. Each step still needs room for its smallest indivisible operation, live activations, caches and runtime. A single short response may be faster on one PC.

The API's [server settings](backend/InfiniteGPU.Backend/appsettings.json) control task limits under `TaskLimits`. `Language:PlacementSearchSteps` and `TaskLimits:Pipelines:WindowSearchSteps` budget the search for faster assignments. `Language:AllowWeightPhases` enables the decoder fallback. `TaskLimits:Pipelines:LegacyProbeKiB` bounds extra bytes the catalog may read to combine nearby metadata requests in an old PyTorch stream. Set it to zero for exact metadata reads. A worker can read through small gaps between assigned columns and discard those bytes to reduce HTTP requests. See [tensor subdivision, measurements and limits](compute/subdivision.fr.md).

The API coordinates real-time sessions on one instance. SignalR delivers assignments. Direct WebRTC links can carry intermediate tensors when participants opt in. A bounded relay handles eligible fallback traffic. The service records task state in SQL Server and stores task files in Azure Blob Storage. Keep the API on one instance until connection routing, admission and in-memory session state are shared.

**Data handling.** Use inputs and models that you may share with other computers. Providers can see their inputs, activations or gradients. The API records requests and results. Peers on direct connections can see each other's network addresses. On Windows the host handles transfers and the model cache. The packaged ONNX, pipeline and language workers execute in network-isolated AppContainers with memory ceilings. Isolation on a provider's PC does not give the requester a confidential computing environment.

## Develop locally

Use .NET 11, SQL Server LocalDB, PowerShell 7.4 or newer and Node.js 22.12 or newer on Windows x64. For the desktop build, install WinUI tooling, the Windows SDK, WebView2 and the x64 Visual C++ runtime. A .NET build of the API alone does not require the desktop toolchain.

In a clean PowerShell session, use a dedicated local database. The example creates a new catalog and a temporary JWT key. Start the Azurite Blob service for local storage operations. Leave Stripe and Resend unconfigured for local API checks. Use the isolated test hosts for external integrations.

```powershell
$env:ASPNETCORE_ENVIRONMENT = 'Development'
$env:ConnectionStrings__DefaultConnection = 'Server=(localdb)\MSSQLLocalDB;Database=InfiniteGPU_Dev;Integrated Security=true;TrustServerCertificate=true'
$env:Database__ApplyMigrationsOnStartup = 'true'
$env:Jwt__Key = [Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(48))
$env:Jwt__AcceptLegacySessions = 'false'
$env:AzureStorage__ConnectionString = 'UseDevelopmentStorage=true'
dotnet run --project backend/InfiniteGPU.Backend --launch-profile http
```

Check `http://localhost:5116/health/live` for HTTP 200 and `/health/ready` for HTTP 204. The second probe checks access to the expected SQL schema. Reuse the local JWT key between runs if sessions must survive restarts. Only development mode with `INFINITEGPU_LOAD_LOCAL_ENV=1` loads a backend `.env` from its working directory. Host environment variables take precedence.

Open [InfiniteGPU.sln](InfiniteGPU.sln) for all .NET projects, the frontend sources and the landing page. Use the x64 configuration for development on Windows. The [server filter](InfiniteGPU.Server.slnf) loads the API, shared libraries and server checks without the Windows toolchain.

Start the [React frontend](frontend/README.md) in a second terminal and launch the x64 Debug target in the main solution or [InfiniteGPU.Desktop.slnx](desktop/InfiniteGPU.Desktop/InfiniteGPU.Desktop.slnx). The WebView2 shell supplies the bridge for sign-in, device monitoring, file pickers and sharing. Model execution uses the worker binaries packaged alongside the shell.

Run `pwsh -File .\local.ps1` from the repository root on Windows x64 with PowerShell 7.4+, .NET 11, Node.js, SQL Server LocalDB and the desktop build prerequisites. The script starts Azurite, the API on port 5116 and Vite on port 5173, then opens **InfiniteGPU · Local**. It reuses the local preview profile, applies migrations to its LocalDB database and keeps local keys protected by Windows. Use `.\local.ps1 -Stop` to stop the three services. The launcher rebuilds the preview automatically when its version or WebView bridge changes, including while the three services are running. Close the local desktop app before using `.\local.ps1 -RebuildDesktop` after other desktop or worker changes.

For a local Release preview, add `-p:InfiniteGpuLocalPreview=true` when publishing the desktop app. This selects the localhost endpoints and a separate instance key, WebView2 profile and model cache under `%LOCALAPPDATA%\InfiniteGPU.Desktop.LocalPreview`. Keep the flag off for distributed packages.

## Verify changes

Run from the repository root. The integration suites use disposable SQL Server LocalDB catalogs. Stripe and mail delivery use test doubles in these suites.

```powershell
dotnet build InfiniteGPU.Server.slnf -c Release
# Full Windows solution, including desktop and test programs
dotnet build InfiniteGPU.sln -c Release -p:Platform=x64
dotnet test tests/InfiniteGPU.HubTests -c Release
dotnet run --project tests/InfiniteGPU.ExecutionTests -c Release -- --placement
dotnet run --project tests/InfiniteGPU.Validation -c Release
dotnet run --project tests/InfiniteGPU.DispatchTests -c Release
dotnet run --project tests/InfiniteGPU.DispatchTests -c Release -- --engine-v2
dotnet run --project tests/InfiniteGPU.ExecutionTests -c Release -- --broker
dotnet run --project tests/InfiniteGPU.DispatchTests -c Release -- --stripe-mode
dotnet run --project tests/InfiniteGPU.ExecutionTests -c Release
dotnet run --project tests/InfiniteGPU.ExecutionTests -c Release -- --completions
dotnet run --project tests/InfiniteGPU.TrainingTests/Coordination -c Release
dotnet run --project tests/InfiniteGPU.MigrationTests -c Release
```

The [ONNX cluster tests](tests/InfiniteGPU.OnnxClusterTests/README.md) exercise inference, training and partitioning with local providers. For a three-process language run, see the [language cluster tests](tests/InfiniteGPU.ClusterTests/README.md). Their model download is opt-in. The [browser checks](frontend/tests/README.md) run against fixtures. The [database guide](backend/README.md) lists the compiled queries and their expected access paths.

[MIT license](LICENSE). Third-party software and model weights retain their own license terms.

