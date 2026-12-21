using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.TrainingTests.Integration;
using Microsoft.AspNetCore.SignalR.Client;
using InfiniteGPU.Desktop.Services;

namespace InfiniteGPU.ClusterTests;

internal sealed partial class ClusterScenario(Uri address, LoopbackIdentity identity, string executable, string cache, bool direct,
    CancellationToken ct) : IAsyncDisposable
{
    private const long MiB = 1048576;
    private const string Pinned = "93efa2f097d58c2a74874c7e644dbc9b0cee75a2";
    private const string Model = "HuggingFaceTB/SmolLM2-135M";
    private readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };
    private readonly HttpClient _http = new(new SocketsHttpHandler { AllowAutoRedirect = false }) { BaseAddress = address };
    private readonly Dictionary<string, HubConnection> _hubs = [];
    private readonly Channel<(string User, ExecutionRequestedDto Grant)> _grants = Channel.CreateUnbounded<(string, ExecutionRequestedDto)>();
    private readonly ConcurrentDictionary<Guid, LanguageProgressDto> _results = new();
    private readonly ConcurrentDictionary<Guid, byte> _closed = new();
    private string _owner = "";
    private bool _gpu;
    private bool _tightGpu;
    private bool _longContext;
    private bool _resume;

    private static void Check(bool value, string name)
    {
        if (!value) throw new InvalidOperationException($"Failed: {name}");
    }

    private async Task<T> ApiAsync<T>(string path, object? body, string user = "")
    {
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", identity.Issue(user == "" ? _owner : user));
        if (body != null) request.Content = JsonContent.Create(body, options: _json);
        using var response = await _http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
        {
            var message = await response.Content.ReadAsStringAsync(ct);
            throw new InvalidOperationException($"Local request {path} returned {response.StatusCode}: {message[..Math.Min(message.Length, 200)]}");
        }
        return await response.Content.ReadFromJsonAsync<T>(_json, ct) ?? throw new InvalidDataException("Empty response.");
    }

    public async Task RunAsync(string owner, string[] users, bool datasetOnly, bool badDigest, bool batch,
        string? python, string secret, bool chat, bool gpu, bool tightGpu)
    {
        _owner = owner;
        _gpu = gpu;
        _tightGpu = tightGpu;
        _longContext = python != null && chat;
        _resume = python == null && !datasetOnly && !badDigest && !batch;
        var anonymous = await _http.PostAsJsonAsync("/api/tasks/language/lease", new LanguageTicketRequest(Guid.NewGuid(), Guid.NewGuid()), ct);
        Check(anonymous.StatusCode == HttpStatusCode.Unauthorized, "private tickets");
        foreach (var user in users.Prepend(owner))
        {
            var hub = new HubConnectionBuilder().WithUrl(new Uri(address, $"/taskhub?deviceIdentifier=pc-{user}"),
                o => o.AccessTokenProvider = () => Task.FromResult<string?>(identity.Issue(user))).Build();
            _hubs.Add(user, hub);
            hub.On<ExecutionRequestedDto>("OnExecutionRequested", grant => { _grants.Writer.TryWrite((user, grant)); });
            hub.On<SubtaskProgressUpdateDto>("OnProgressUpdate", progress =>
            {
                if (progress.Language != null && user == owner) _results[progress.Subtask.TaskId] = progress.Language;
            });
            hub.On<TaskDto>("TaskCompleted", task => { if (user == owner) _closed[task.Id] = 1; });
            await hub.StartAsync(ct);
            if (user == owner) continue;
            var hardware = new HardwareCapabilitiesDto
            {
                ProtocolVersion = 2, SupportsLanguage = true, ExecutionProvider = "cpu", CpuEstimatedTops = 4,
                TotalRamBytes = 16 * 1024 * MiB, AvailableRamBytes = 1024 * MiB, MaxConcurrentTasks = 1,
                LanguageMemoryBytes = AdvertisedBytes(user), LanguageCacheBytes = 2048 * MiB, MemoryBandwidthGBps = 12,
                TotalDiskBytes = 64 * 1024 * MiB, AvailableDiskBytes = 8192 * MiB, NetworkDownloadMbps = 120,
                NetworkUploadMbps = 30, NetworkLatencyMs = 20
            };
            await hub.InvokeAsync("JoinAvailableTasks", user, "Provider", hardware, ct);
            var inventory = CreateProvider(user).CachedModels(ct);
            await hub.InvokeAsync("ReportCachedModels", inventory, ct);
            Console.WriteLine($"INVENTORY {user} restored {inventory.Count} revision(s).");
        }

        if (python != null)
        {
            await SdkAsync(python, secret, chat);
            return;
        }

        LanguageTaskRequest Job(int workers, TaskType type, string prompt, Guid? resume = null) => new()
        {
            TaskId = Guid.NewGuid(), Model = Model, Revision = Pinned, Name = "Local validation", Type = type,
            Prompt = prompt, MaxNewTokens = 3, WorkerCount = workers, Epochs = 4, AdapterRank = 4,
            LearningRate = 0.1, ContextTokens = 128, ResumeFromTaskId = resume
        };
        if (batch)
        {
            var input = string.Join("\r\n", "\"The capital of France is\"", "{\"text\":\"Water freezes at zero degrees\"}",
                "", "\"When I look up at night, I see the\"", "\"Le ciel est\"");
            var multi = Job(3, TaskType.Inference, input) with { JsonLines = true, Precision = "float32", MaxNewTokens = 3 };
            var preview = await ApiAsync<LanguagePlanDto>("/api/tasks/language/plan", multi);
            Check(preview.SequenceCount == 4 && preview.Precision == "float32", "batch plan");
            var result = await ExecuteAsync(multi);
            Check(JsonSerializer.Deserialize<string[]>(result.Text!)!.SequenceEqual(
                [" the capital of", " Celsius, but", " stars, and", "e un c"]), "independent HF tokens in input order");
            var native = Job(2, TaskType.Inference, "Water freezes at zero degrees") with { Precision = "bfloat16" };
            var plan = await ApiAsync<LanguagePlanDto>("/api/tasks/language/plan", native);
            Check(plan.Precision == "bfloat16", "native precision");
            var prediction = await ExecuteAsync(native);
            Check(prediction.Text?.StartsWith(" Celsius", StringComparison.Ordinal) == true, "BF16 inference");
            var stopped = await ExecuteAsync(Job(3, TaskType.Inference, "Water freezes at zero degrees") with
                { Stop = [", but"], MaxNewTokens = 8 });
            Check(stopped.Text == " Celsius", "stop across two token boundaries");
            var stopBatch = await ExecuteAsync(multi with { TaskId = Guid.NewGuid(), Stop = [",", " of"] });
            Check(JsonSerializer.Deserialize<string[]>(stopBatch.Text!)!.SequenceEqual(
                [" the capital", " Celsius", " stars", "e un c"]), "stop affects only the matching prompt");
            Console.WriteLine("PASS 4 ordered JSONL prompts, 3 workers and native BF16 on 2 workers.");
            return;
        }
        if (datasetOnly || badDigest)
        {
            string[] samples = ["Water freezes at zero degrees Celsius", "When I look up at night, I see the stars",
                "The opposite of up is down", "The color of the sky is blue", "Longer inputs are processed in smaller windows."];
            var input = string.Join("\r\n", samples.Select(text => JsonSerializer.Serialize(new { text, meta = new string('a', 31000) })));
            var bytes = Encoding.UTF8.GetBytes("\uFEFF" + input);
            Check(bytes.Length > 131072, "use a file larger than an inline prompt");
            var request = Job(3, TaskType.Train, "") with
            {
                DatasetBytes = bytes.Length, JsonLines = true, SequencesPerStep = 3, Epochs = 2
            };
            var initialPlan = await ApiAsync<LanguagePlanDto>("/api/tasks/language/plan", request);
            Check(initialPlan.ScratchBytes > bytes.Length && initialPlan.SequencesPerStep == 3, "scratch and batch");
            var ticket = await ApiAsync<Upload>("/api/tasks/upload-url", new
            {
                taskId = request.TaskId, subtaskId = Guid.NewGuid(), inputName = "dataset", fileExtension = "jsonl",
                fileType = TaskUploadFileType.Input
            });
            Check(new Uri(ticket.UploadUri).IsLoopback, "loopback only");
            using var response = await _http.PutAsync(ticket.UploadUri, new ByteArrayContent(bytes), ct);
            response.EnsureSuccessStatusCode();
            request = request with { DatasetUrl = ticket.BlobUri, DatasetSha256 = badDigest ? new string('0', 64) :
                Convert.ToHexString(SHA256.HashData(bytes)) };
            if (badDigest)
            {
                try { await ExecuteAsync(request); }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or InvalidDataException)
                {
                    var state = await ApiAsync<SubtaskDto[]>($"/api/tasks/{request.TaskId:D}/subtasks", null);
                    Check(state.Length == 3 && state.All(s => s.CostUsd == 0 && s.Status != SubtaskStatus.Completed) &&
                        !_closed.ContainsKey(request.TaskId) && !_results.ContainsKey(request.TaskId), "no debit or update");
                    await ApiAsync<JsonElement>($"/api/tasks/{request.TaskId:D}/cancel", new { });
                    Check(!Directory.EnumerateFiles(cache, "training-*.tmp", SearchOption.AllDirectories).Any(), "scratch removed");
                    Console.WriteLine("PASS altered dataset rejected before training, all charges zero, no scratch files.");
                    return;
                }
                throw new InvalidOperationException("Bad dataset accepted.");
            }
            var file = await ExecuteAsync(request);
            Check(file.Version == 4 && file.Loss > 0, "two updates per epoch with one partial batch");
            Check(file.Loss < file.FirstLoss, "improved token-weighted epoch loss");
            var inline = await ExecuteAsync(Job(3, TaskType.Train, string.Join("\n", samples.Select(s => JsonSerializer.Serialize(s))))
                with { JsonLines = true, SequencesPerStep = 3, Epochs = 2 });
            Check(inline.Version == file.Version && inline.FirstLoss == file.FirstLoss && inline.Loss == file.Loss, "stream vs inline");
            Check(!Directory.EnumerateFiles(cache, "training-*.tmp", SearchOption.AllDirectories).Any(), "scratch removed");
            Console.WriteLine("PASS file vs inline JSONL, 5 examples, 2 epochs, short last batch, identical loss and clean scratch.");
            return;
        }
        var first = Job(3, TaskType.Inference, "Water freezes at zero degrees");
        var alone = await ApiAsync<LanguagePlanDto>("/api/tasks/language/plan", first with { WorkerCount = 1, Precision = "float32" });
        long offered = users.Max(AdvertisedBytes);
        Check(alone.Stages.Count == 1 && alone.Queued == (alone.Stages[0].PeakBytes > offered),
            "single-device eligibility follows advertised memory");
        Check(alone.Queued == !_tightGpu, "only the 768 MiB offer fits the whole FP32 model");
        Console.WriteLine($"Single FP32 stage {alone.Stages[0].PeakBytes / (double)MiB:F1} MiB, " +
            $"largest advertised budget {offered / MiB} MiB, queued {alone.Queued}.");
        var initial = await ExecuteAsync(first);
        Check(initial.Text?.StartsWith(" Celsius", StringComparison.Ordinal) == true, "next word");
        if (_tightGpu)
        {
            Console.WriteLine("PASS 28/1/1 layers, 768 MiB GPU leader, 216 MiB CPU followers, next word verified.");
            return;
        }
        var second = await ExecuteAsync(Job(3, TaskType.Inference, "When I look up at night, I see the"));
        Check(second.Text?.StartsWith(" stars", StringComparison.Ordinal) == true && second.Transferred == 0, "cache hits and prediction");
        var train = Job(3, TaskType.Train, "Water freezes at zero degrees Celsius");
        var trained = await ExecuteAsync(train);
        Check(trained.Version == 4 && trained.Loss is > 0 and < 4.1 && trained.Loss < trained.FirstLoss, "improved loss");
        var resumed = await ExecuteAsync(Job(4, TaskType.Train, train.Prompt, train.TaskId));
        Check(resumed.Version == 8 && resumed.FirstLoss < trained.Loss && resumed.Loss < resumed.FirstLoss, "resumed on 4");
        var replay = await ExecuteAsync(Job(2, TaskType.Inference, first.Prompt, resumed.Id));
        Check(replay.Text?.StartsWith(" Celsius", StringComparison.Ordinal) == true && replay.Version == 8, "resumed on two");
    }

    private sealed record Upload(string BlobUri, string UploadUri);
    private sealed record Output(Guid Id, string? Text, double? FirstLoss, double? Loss, int Version, long Transferred);

    private async Task<Output> ExecuteAsync(LanguageTaskRequest job)
    {
        var time = Stopwatch.StartNew();
        var plan = await ApiAsync<LanguagePlanDto>("/api/tasks/language/plan", job);
        var peaks = string.Join("/", plan.Stages.Select(p => $"{p.PeakBytes / (double)MiB:F1}"));
        Console.WriteLine($"Plan {job.Type}, {plan.Precision}, {job.WorkerCount} workers, layers " +
            $"{string.Join("/", plan.Stages.Select(p => p.LayerCount))}, {peaks} MiB, queued {plan.Queued}.");
        Check(plan.TotalModelBytes == 269030016 && plan.Stages.Count == job.WorkerCount && !plan.Queued, "placement");
        if (_tightGpu) Check(plan.Stages.Select(p => p.LayerCount).SequenceEqual([28, 1, 1]), "unbalanced placement");
        var created = await ApiAsync<TaskDto>("/api/tasks/language", job);
        var duplicate = await ApiAsync<TaskDto>("/api/tasks/language", job);
        Check(created.Id == job.TaskId && duplicate.Id == created.Id, "idempotent submit");
        var workers = new List<(string User, ExecutionRequestedDto Grant)>();
        for (int i = 0; i < job.WorkerCount; i++)
        {
            var work = await _grants.Reader.ReadAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(35), ct);
            Check(work.Grant.Subtask.TaskId == job.TaskId && work.Grant.Subtask.ExecutionSpec?.Language != null, "assignment");
            workers.Add(work);
        }
        Check(workers.DistinctBy(w => w.User).Count() == workers.Count, "distinct providers");
        var receipts = await Task.WhenAll(workers.Select(w => RunWorkerAsync(w.User, w.Grant)));
        Check(receipts.DistinctBy(r => r.ProcessId).Count() == job.WorkerCount, "separate processes");
        if (_gpu && job.Type == TaskType.Train && job.WorkerCount == _hubs.Count - 1)
            Check(receipts.Sum(r => r.GpuBackwardCalls) > 0, "native GPU gradients");
        Check(receipts.Sum(r => r.Bytes) == 269030016 && receipts.Select(r => r.Positions).Distinct().Count() == 1, "full coverage");
        if (direct) Check(receipts.Sum(r => r.DirectLinks) == (workers.Count - 1) * 2, "direct transfer");
        var completed = await ApiAsync<SubtaskDto[]>($"/api/tasks/{created.Id:D}/subtasks", null);
        Check(completed.Length == workers.Count && completed.All(s => s.Status == SubtaskStatus.Completed), "settled group");
        Check(_results.ContainsKey(job.TaskId) && _closed.ContainsKey(job.TaskId), "live events");
        var leader = completed.Single(s => s.ExecutionSpec?.Language?.Index == 0);
        var outputName = job.JsonLines && job.Type == TaskType.Inference ? "texts" : "text";
        var text = leader.OutputArtifacts.SingleOrDefault(a => a.TensorName == outputName)?.Payload;
        var metrics = leader.OutputArtifacts.Single(a => a.TensorName == "stage").Payload!;
        using var json = JsonDocument.Parse(metrics);
        var report = json.RootElement;
        var loss = report.GetProperty("loss").Deserialize<double?>();
        var initial = report.GetProperty("initialLoss").Deserialize<double?>();
        int version = report.GetProperty("version").GetInt32();
        if (job.Type == TaskType.Inference)
        {
            var usage = report.GetProperty("usage");
            var generated = usage.GetProperty("generatedTokens").Deserialize<int[]>()!;
            var reasons = usage.GetProperty("finishReasons").Deserialize<string[]>()!;
            Check(generated.Length == plan.SequenceCount &&
                usage.GetProperty("promptTokens").GetInt32() + generated.Sum() - generated.Length ==
                report.GetProperty("tokenCount").GetInt32(), "exact generated and prompt counters");
            if (job.Stop?.Contains(", but") == true)
                Check(generated.Single() == 3 && reasons.Single() == "stop" &&
                    usage.GetProperty("promptTokens").GetInt32() == 5, "usage includes invisible stop tokens");
            if (job.Stop?.Contains(",") == true)
                Check(generated.SequenceEqual([3, 2, 2, 3]) &&
                    reasons.SequenceEqual(["stop", "stop", "stop", "length"]), "ordered batch accounting");
        }
        long bytes = receipts.Sum(r => r.Transferred);
        Console.WriteLine($"Completed {time.Elapsed.TotalSeconds:F2}s. PIDs {string.Join(",", receipts.Select(r => r.ProcessId))}. Weights {bytes:N0}, data sent {receipts.Sum(r => r.Sent):N0}, version {version}, result '{text}', loss {initial:G8} -> {loss:G8}.");
        return new(created.Id, text, initial, loss, version, bytes);
    }

    private int WorkerMiB(string user)
    {
        if (_gpu && user == "local-provider-1") return 768;
        if (_tightGpu) return 216;
        // Chat reserves 4096 continuation tokens. Replaying FP32 adapters across just two
        // workers needs extra space on those workers. Even 512 MiB cannot hold all FP32 weights.
        if (_longContext || _resume && user is "local-provider-1" or "local-provider-2") return 512;
        return 450;
    }

    private long AdvertisedBytes(string user)
    {
        long process = WorkerMiB(user) * MiB;
        if (!_gpu || _tightGpu || user != "local-provider-1") return process;
        // The general scheduler may fill a CPU reservation right up to the process limit.
        // A test requiring GPU work needs room for the driver and both copies of a matrix.
        // Keep the 768 MiB Job ceiling. The separate --tight-gpu case exercises 28/1/1.
        long stage = process - 96 * MiB;
        Check(ProcessBudget.ProjectionBytes(process, stage, 128 * MiB) >= 32 * MiB, "GPU test headroom");
        return stage;
    }

    private LanguageNodeClient CreateProvider(string user) => new(_http, new LanguageNodeSettings
        {
            Enabled = true, MemoryMiB = WorkerMiB(user), CacheMiB = 2048, Threads = 1, ContextTokens = 32768,
            ProjectionDevice = _gpu && user == "local-provider-1" ? "directx" : "cpu", DirectXMiB = 128,
            MaxSeconds = 240, DirectConnections = direct
        }, executable, "infinitegpu.blob.core.windows.net", Path.Combine(cache, user), true);

    private async Task<LanguageNodeReceipt> RunWorkerAsync(string user, ExecutionRequestedDto grant)
    {
        var hub = _hubs[user];
        var id = grant.Subtask.Id;
        var stage = grant.Subtask.ExecutionSpec!.Language!;
        Check(stage.PeakBytes <= AdvertisedBytes(user), "placement fits the advertised model budget");
        var node = CreateProvider(user);
        if (_gpu && user == "local-provider-1")
        {
            var adapter = WindowsAdapter.Enumerate(-2).OrderByDescending(a => a.Info.AvailableGb).First();
            long available = (long)(adapter.Info.AvailableGb.GetValueOrDefault() * 1024 * MiB);
            long projection = ProcessBudget.ProjectionBytes(WorkerMiB(user) * MiB, stage.PeakBytes, Math.Min(128 * MiB, available / 2));
            Console.WriteLine($"DirectX stage {stage.Index} reserves {stage.PeakBytes / (double)MiB:F1} MiB, projections up to {projection / (double)MiB:F1} MiB.");
            Check(available >= 64 * MiB && projection >= MiB, "GPU and driver memory available");
            node.ConfigureAdapter(adapter.Luid, available, null, null);
        }
        await hub.InvokeAsync("ReportLeaseProgress", id, grant.LeaseId, 5, ct);
        using var work = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var heartbeat = MaintainAsync();
        async Task MaintainAsync()
        {
            try
            {
                using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
                while (await timer.WaitForNextTickAsync(work.Token))
                    await hub.InvokeAsync("ReportLeaseProgress", id, grant.LeaseId, 8, work.Token);
            }
            catch (OperationCanceledException) when (work.IsCancellationRequested) { }
        }
        try
        {
            var result = await node.RunAsync(grant, identity.Issue(user), (_, _) => Task.CompletedTask, ct);
            if (_gpu && user == "local-provider-1")
            {
                Check(result.GpuForwardCalls > 0, "native GPU calls");
                Console.WriteLine($"PASS DirectX pid {result.ProcessId}, projections {result.GpuForwardCalls}, gradients {result.GpuBackwardCalls}.");
            }
            var inventory = node.CachedModels(ct);
            var prefix = LanguageStageDto.CachePrefix(stage.Model, stage.Revision);
            Check(inventory.Any(k => k.StartsWith(prefix, StringComparison.Ordinal)), "current model in inventory");
            await hub.InvokeAsync("ReportCachedModels", inventory, ct);
            return result;
        }
        finally
        {
            await work.CancelAsync();
            try { await heartbeat; }
            // A lease can close concurrently with the last timer tick. The node's durable
            // acceptance or its original exception is the authoritative outcome.
            catch (Microsoft.AspNetCore.SignalR.HubException) when (work.IsCancellationRequested) { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var hub in _hubs.Values) await hub.DisposeAsync();
        _http.Dispose();
    }
}
