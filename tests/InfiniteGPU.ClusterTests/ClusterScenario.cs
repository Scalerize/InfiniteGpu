using System.Collections.Concurrent;
using System.Globalization;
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
    CancellationToken ct, TensorClusterFixture? fixture = null, RunTarget target = RunTarget.Network,
    ToolSqlProbe? probe = null) : IAsyncDisposable
{
    private const long MiB = 1048576;
    private const string Pinned = "93efa2f097d58c2a74874c7e644dbc9b0cee75a2";
    private const string Model = "HuggingFaceTB/SmolLM2-135M";
    private readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };
    private readonly HttpClient _http = new(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false })
        { BaseAddress = address.IsLoopback ? address : throw new InvalidOperationException("The cluster host must be local.") };
    private readonly Dictionary<string, HubConnection> _hubs = [];
    private readonly Channel<(string User, ExecutionRequestedDto Grant)> _grants = Channel.CreateUnbounded<(string, ExecutionRequestedDto)>();
    private readonly ConcurrentDictionary<Guid, LanguageProgressDto> _results = new();
    private readonly ConcurrentDictionary<Guid, byte> _closed = new();
    private string _owner = "";
    private string _firstDevice = "";

    // Keep distinct hardware identifiers, caches and SignalR clients even when
    // several devices authenticate with the requester's test identity.
    private string Account(string device) =>
        target == RunTarget.Personal || target == RunTarget.Mixed && device == _firstDevice ? _owner : device;

    private string LanguagePath => TasksPath + "/language";
    private string TasksPath => target switch
    {
        RunTarget.Personal => "/api/personal/tasks",
        RunTarget.Mixed => "/api/mixed/tasks",
        _ => "/api/tasks"
    };
    private bool _gpu;
    private bool _tightGpu;
    private bool _longContext;
    private bool _tools;
    private int _toolTextUpdates;
    private bool _paged;
    private bool _phases;
    private bool _resume;
    private int _cacheMiB = 2048;

    private static void Check(bool value, string name)
    {
        if (!value) throw new InvalidOperationException($"Failed: {name}");
    }

    private async Task<T> ApiAsync<T>(string path, object? body, string user = "", bool measure = false)
    {
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, path);
        if (measure) request.Headers.Add(ToolSqlProbe.Header, "1");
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
        string? python, string secret, bool chat, bool gpu, bool tightGpu, bool late, bool paged, bool phases, bool tools = false)
    {
        _owner = owner;
        _firstDevice = users[0];
        _gpu = gpu;
        _tightGpu = tightGpu;
        _longContext = python != null && chat;
        _tools = tools;
        if (tools) users = users[..1];
        _paged = paged;
        _phases = phases;
        if (late) _cacheMiB = 192;
        if (phases)
        {
            users = users[..2];
            _cacheMiB = 126;
        }
        _resume = fixture == null && python == null && !tools && !datasetOnly && !badDigest && !batch && !late && !phases;
        LanguageTaskRequest? waiting = null;
        LanguagePlanDto? queuedPlan = null;
        var anonymous = await _http.PostAsJsonAsync("/api/tasks/language/lease", new LanguageTicketRequest(Guid.NewGuid(), Guid.NewGuid()), ct);
        Check(anonymous.StatusCode == HttpStatusCode.Unauthorized, "private tickets");
        foreach (var user in users.Prepend(owner))
        {
            var hub = new HubConnectionBuilder().WithUrl(new Uri(address, $"/taskhub?deviceIdentifier=pc-{user}"),
                o => o.AccessTokenProvider = () => Task.FromResult<string?>(identity.Issue(Account(user)))).Build();
            _hubs.Add(user, hub);
            hub.On<ExecutionRequestedDto>("OnExecutionRequested", grant => { _grants.Writer.TryWrite((user, grant)); });
            hub.On<SubtaskProgressUpdateDto>("OnProgressUpdate", progress =>
            {
                if (progress.Language == null || user != owner) return;
                if (_tools && progress.Language.Text != null) Interlocked.Increment(ref _toolTextUpdates);
                _results[progress.Subtask.TaskId] = progress.Language;
            });
            hub.On<TaskDto>("TaskCompleted", task => { if (user == owner) _closed[task.Id] = 1; });
            await hub.StartAsync(ct);
            if (user == owner)
            {
                if (late)
                {
                    // A single late arrival can now process several weight groups
                    // in succession. Explicitly require the two independent owners.
                    waiting = Job(2, TaskType.Inference,
                        "\"Water freezes at zero degrees\"\n\"The capital of France is\"") with
                        { Precision = "float32", JsonLines = true };
                    queuedPlan = await ApiAsync<LanguagePlanDto>("/api/tasks/language/plan", waiting);
                    Check(queuedPlan.Queued && queuedPlan.WorkersOnline == 0 && queuedPlan.Stages.Count == 2 &&
                        queuedPlan.Stages.Sum(p => p.LayerCount) == 30, "no fake device before connection");
                    var pending = await ApiAsync<TaskDto>("/api/tasks/language", waiting);
                    Check(pending.Id == waiting.TaskId && pending.SubtasksCount == 2, "pending cohort");
                    Console.WriteLine("Queued with no workers, awaiting both participants.");
                }
                continue;
            }
            var hardware = new HardwareCapabilitiesDto
            {
                ProtocolVersion = HardwareCapabilitiesDto.ProfileProtocol,
                DeviceKind = ClientDeviceKind.Desktop, OperatingSystem = DeviceOperatingSystem.Windows,
                Engines = new(WorkerEngineProfileDto.Revision)
                {
                    LoraTraining = true, AcceleratorsAllowed = false,
                    Limits = new(16 * 1024 * MiB, 0, 64 * 1024 * MiB, null)
                },
                SupportsLanguage = true, ExecutionProvider = "cpu", CpuEstimatedTops = 4,
                TotalRamBytes = 16 * 1024 * MiB, AvailableRamBytes = (_tools ? 3072 : 1024) * MiB, MaxConcurrentTasks = 1,
                LanguageMemoryBytes = AdvertisedBytes(user), LanguageCacheBytes = _cacheMiB * MiB, MemoryBandwidthGBps = 12,
                TotalDiskBytes = 64 * 1024 * MiB, AvailableDiskBytes = 8192 * MiB, NetworkDownloadMbps = 120,
                NetworkUploadMbps = 30, NetworkLatencyMs = 20
            };
            await hub.InvokeAsync("JoinProfiledTasks", hardware, ct);
            var inventory = CreateProvider(user).CachedModels(ct);
            await hub.InvokeAsync("ReportCachedModels", inventory, ct);
            Console.WriteLine($"INVENTORY {user} restored {inventory.Count} revision(s).");
        }

        if (fixture != null)
        {
            await TensorAsync(fixture);
            return;
        }

        if (waiting != null && queuedPlan != null)
        {
            var sameTask = await ApiAsync<TaskDto>("/api/tasks/language", waiting);
            Check(sameTask.Id == waiting.TaskId, "pending replay");
            var result = await CompleteAsync(waiting, queuedPlan, sameTask, Stopwatch.StartNew());
            Check(JsonSerializer.Deserialize<string[]>(result.Text!)!.SequenceEqual(
                [" Celsius, but", " the capital of"]), "preserved prompt and sequence order");
            Console.WriteLine("PASS late arrivals repartitioned an untouched FP32 request and preserved both items.");
            return;
        }

        if (python != null || tools)
        {
            if (python != null) await SdkAsync(python, secret, chat);
            else await ToolApplicationsAsync(secret);
            if (tools)
            {
                Check(_results.Count == (python != null ? 3 : 4) && Volatile.Read(ref _toolTextUpdates) == 0,
                    "tool jobs publish progress without provisional text");
                Console.WriteLine("PASS SignalR progress without provisional tool content.");
            }
            return;
        }

        LanguageTaskRequest Job(int workers, TaskType type, string prompt, Guid? resume = null) => new()
        {
            TaskId = Guid.NewGuid(), Model = Model, Revision = Pinned, Name = "Local validation", Type = type,
            Prompt = prompt, MaxNewTokens = 3, WorkerCount = workers, Epochs = 4, AdapterRank = 4,
            LearningRate = 0.1, ContextTokens = 128, ResumeFromTaskId = resume
        };
        if (phases)
        {
            var task = Job(2, TaskType.Inference, "Water freezes at zero degrees") with
                { Precision = "float32", MaxNewTokens = 2 };
            var plan = await ApiAsync<LanguagePlanDto>("/api/tasks/language/plan", task);
            Check(!plan.Queued && plan.Stages.Count == 2 && plan.TotalModelBytes > 2 * _cacheMiB * MiB &&
                plan.Stages.All(s => s.DiskBytes <= _cacheMiB * MiB), "two real volumes below total model size");
            var result = await ExecuteAsync(task);
            Check(result.Text == " Celsius," && result.Transferred > 0, "prediction after reloading the weight phases");
            Console.WriteLine($"PASS {plan.TotalModelBytes} logical bytes, two {_cacheMiB} MiB volumes, " +
                $"{result.Transferred} cumulative transferred bytes, two predicted tokens.");
            return;
        }
        if (paged)
        {
            string story = string.Concat(Enumerable.Repeat("The river runs through an ancient town. ", 238));
            string[] prompts = ["Water freezes at zero degrees", story + "The capital of France is"];
            var input = string.Join('\n', prompts.Select(p => JsonSerializer.Serialize(p)));
            var task = Job(2, TaskType.Inference, input) with
                { Precision = "float32", ContextTokens = 8192, JsonLines = true };
            var plan = await ApiAsync<LanguagePlanDto>("/api/tasks/language/plan", task);
            long history = 2L * 30 * 192 * sizeof(float) * task.ContextTokens * 2;
            Check(plan.ConcurrentSequences == 2 && plan.SequenceCount == 2 && plan.ScratchBytes == history &&
                plan.TotalModelBytes + history > 2 * WorkerMiB(users[0]) * MiB &&
                plan.Stages.Sum(s => s.DiskBytes) > plan.TotalModelBytes + history,
                "paged history and model costs are disjoint");
            var result = await ExecuteAsync(task);
            var outputs = JsonSerializer.Deserialize<string[]>(result.Text!)!;
            Check(outputs.Length == 2 && outputs[0] == " Celsius, but" && !string.IsNullOrEmpty(outputs[1]),
                "paged history kept prompt order");
            Console.WriteLine($"PASS {plan.TotalModelBytes} weight bytes, {history} paged bytes, 2 simultaneous prompts.");
            return;
        }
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
                DatasetBytes = bytes.Length, JsonLines = true, SequencesPerStep = 3, Epochs = 2, MaxTrainingSteps = 4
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
                with { JsonLines = true, SequencesPerStep = 3, Epochs = 2, MaxTrainingSteps = 4 });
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
        Check(!alone.Queued, "a streamed single-device inference fits when full FP32 residency does not");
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
    private sealed record TrainingQuote(string QuoteId, string MaximumUsd, string Unit, int Units, DateTimeOffset ExpiresAtUtc);
    private sealed record Output(Guid Id, string? Text, double? FirstLoss, double? Loss, int Version, long Transferred,
        Guid? SingleRank);

    private async Task RejectTrainingAsync(string path, LanguageTaskRequest job, HttpStatusCode expected)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", identity.Issue(_owner));
        request.Content = JsonContent.Create(job, options: _json);
        using var response = await _http.SendAsync(request, ct);
        Check(response.StatusCode == expected, $"LoRA admission rejected with {(int)response.StatusCode}, expected {(int)expected}");
    }

    private async Task<Output> ExecuteAsync(LanguageTaskRequest job, bool failFollower = false)
    {
        // The real desktop renews capacity. A cold Hub download may outlive availability of the idle peers.
        var capacity = new AvailableCapacityDto(1024 * MiB, 0, 8192 * MiB, 120, 30, 20);
        foreach (var (provider, hub) in _hubs)
            if (provider != _owner) await hub.InvokeAsync("ReportCapacity", capacity, ct);
        var time = Stopwatch.StartNew();
        if (job.Type == TaskType.Train)
        {
            // The inline fixtures fit a single optimizer step per epoch unless an explicit
            // limit is supplied for the multi-batch file/JSONL comparison.
            int maxTrainingSteps = job.MaxTrainingSteps ?? job.Epochs;
            if (fixture != null)
                await RejectTrainingAsync(LanguagePath, job with { MaxTrainingSteps = maxTrainingSteps },
                    HttpStatusCode.BadRequest);
            var quote = await ApiAsync<TrainingQuote>(TasksPath + "/training/quote",
                new { job.TaskId, source = "language", maxTrainingSteps });
            var maximum = decimal.Parse(quote.MaximumUsd, CultureInfo.InvariantCulture);
            Check(quote.QuoteId.Length == 48 && quote.Unit == "step" && quote.Units == maxTrainingSteps &&
                (target == RunTarget.Personal ? maximum == 0 : maximum > 0), "LoRA step quote for destination");
            job = job with { MaxTrainingSteps = maxTrainingSteps, QuoteId = quote.QuoteId, MaxCostUsd = maximum };
            if (fixture != null && job.WorkerCount == 1)
            {
                if (maximum > 0)
                    await RejectTrainingAsync(LanguagePath, job with { MaxCostUsd = .000000000001m },
                        HttpStatusCode.PaymentRequired);
                var clock = fixture.QuoteClock;
                clock.Advance(checked((int)(quote.ExpiresAtUtc - clock.GetUtcNow()).TotalSeconds));
                Check(clock.GetUtcNow() == quote.ExpiresAtUtc, "exact LoRA quote deadline");
                await RejectTrainingAsync(LanguagePath, job, HttpStatusCode.Conflict);
                var renewed = await ApiAsync<TrainingQuote>(TasksPath + "/training/quote",
                    new { job.TaskId, source = "language", maxTrainingSteps });
                Check(renewed.QuoteId != quote.QuoteId && renewed.MaximumUsd == quote.MaximumUsd &&
                    renewed.ExpiresAtUtc > quote.ExpiresAtUtc, "fresh LoRA quote for identical optimizer steps");
                job = job with { QuoteId = renewed.QuoteId };
                Console.WriteLine($"PASS LoRA {target} exact expiry refused before admission, refreshed quote retained the ceiling.");
            }
        }
        var plan = await ApiAsync<LanguagePlanDto>(LanguagePath + "/plan", job);
        var peaks = string.Join("/", plan.Stages.Select(p => $"{p.PeakBytes / (double)MiB:F1}"));
        Console.WriteLine($"Plan {job.Type}, {plan.Precision}, {job.WorkerCount} workers, layers " +
            $"{string.Join("/", plan.Stages.Select(p => p.LayerCount))}, {peaks} MiB, queued {plan.Queued}.");
        Check((fixture != null ? plan.TotalModelBytes >= fixture.ModelBytes : plan.TotalModelBytes == 269030016) &&
            plan.Stages.Count == job.WorkerCount && !plan.Queued, "placement");
        if (_tightGpu) Check(plan.Stages.Select(p => p.LayerCount).SequenceEqual([28, 1, 1]), "unbalanced placement");
        var created = await ApiAsync<TaskDto>(LanguagePath, job);
        var duplicate = await ApiAsync<TaskDto>(LanguagePath, job);
        Check(created.Id == job.TaskId && duplicate.Id == created.Id && created.EstimatedCost == duplicate.EstimatedCost &&
            created.Personal == duplicate.Personal && created.Mixed == duplicate.Mixed, "idempotent submit");
        if (job.Type == TaskType.Train)
        {
            Check(created.EstimatedCost <= job.MaxCostUsd && (created.EstimatedCost == 0) == created.Personal,
                "LoRA hold within accepted quote");
            if (fixture != null)
            {
                var other = target == RunTarget.Network ? "/api/mixed/tasks" : "/api/tasks";
                await RejectTrainingAsync(other + "/language", job, created.Personal
                    ? HttpStatusCode.BadRequest : HttpStatusCode.Conflict);
                var updated = await ApiAsync<TrainingQuote>(TasksPath + "/training/quote",
                    new { job.TaskId, source = "language", job.MaxTrainingSteps });
                Check(updated.QuoteId != job.QuoteId && decimal.Parse(updated.MaximumUsd, CultureInfo.InvariantCulture)
                    == job.MaxCostUsd, "LoRA quote refreshed for the same price");
                var replay = await ApiAsync<TaskDto>(LanguagePath, job with { QuoteId = updated.QuoteId });
                Check(replay.Id == created.Id && replay.EstimatedCost == created.EstimatedCost &&
                    replay.Personal == created.Personal && replay.Mixed == created.Mixed, "LoRA replay retained destination and ceiling");
            }
        }
        Check(created.Personal == (target == RunTarget.Personal) && created.Mixed == (target == RunTarget.Mixed),
            "language task destination");
        return await CompleteAsync(job, plan, created, time, failFollower);
    }

    private async Task<List<(string User, ExecutionRequestedDto Grant)>> ReceiveWorkersAsync(LanguageTaskRequest job)
    {
        int count = Math.Max(1, job.WorkerCount);
        var workers = new List<(string User, ExecutionRequestedDto Grant)>();
        for (int i = 0; i < count; i++)
        {
            var work = await _grants.Reader.ReadAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(35), ct);
            TestHost.ComputeLeaseProbe.Verify(work.Grant);
            Check(work.Grant.Subtask.TaskId == job.TaskId && work.Grant.Subtask.ExecutionSpec?.Language != null, "assignment");
            var stage = work.Grant.Subtask.ExecutionSpec!.Language!;
            if (job.WorkerCount == 0 && i == 0)
            {
                count = stage.Count;
                Check(count >= 2 && count < _hubs.Count, "late arrival group fits the actual devices");
            }
            Check(stage.Count == count && stage.PeakBytes <= AdvertisedBytes(work.User), "memory per participant");
            Check(stage.DiskBytes <= _cacheMiB * MiB, "storage per participant");
            workers.Add(work);
        }
        Check(workers.DistinctBy(w => w.User).Count() == workers.Count, "distinct providers");
        if (fixture != null)
        {
            Check(workers.All(w => w.Grant.ProviderUserId == Account(w.User) &&
                w.Grant.Personal == (Account(w.User) == _owner)), "grant owner and local execution flag");
            int local = workers.Count(w => w.Grant.Personal);
            Check(target switch
            {
                RunTarget.Personal => local == workers.Count,
                RunTarget.Mixed => workers.Count == 4 ? local == 1 : local <= 1,
                _ => local == 0
            }, "language worker destination");
        }
        return workers;
    }

    private async Task<Output> CompleteAsync(LanguageTaskRequest job, LanguagePlanDto plan, TaskDto created, Stopwatch time,
        bool failFollower = false)
    {
        var workers = await ReceiveWorkersAsync(job);
        Guid? failedAssignment = null;
        if (failFollower)
        {
            // Only the requester's monitoring connection goes away. A personal provider
            // authenticates separately with the same account and keeps its hardware identity.
            var observer = _hubs[_owner];
            var previousConnection = observer.ConnectionId;
            await observer.StopAsync(ct);
            Check(observer.State == HubConnectionState.Disconnected, "owner offline during retry");
            await RejectTensorGroupAsync(workers);
            var old = workers.Select(w => w.Grant.LeaseId).ToHashSet();
            var previous = workers.ToDictionary(w => w.Grant.Subtask.ExecutionSpec!.Language!.Index, w => w.Grant.Subtask.Id);
            failedAssignment = previous[1];
            workers = await ReceiveWorkersAsync(job);
            Check(workers.All(w => !old.Contains(w.Grant.LeaseId)), "fresh lease for every reassigned rank");
            Check(workers.All(w => w.Grant.Subtask.ExecutionSpec!.Language!.Index == 1
                ? w.Grant.Subtask.Id != failedAssignment
                : w.Grant.Subtask.Id == previous[w.Grant.Subtask.ExecutionSpec.Language.Index]), "healthy ranks keep their retry budget");
            await observer.StartAsync(ct);
            Check(observer.ConnectionId != null && previousConnection != observer.ConnectionId, "fresh owner connection");
        }
        int count = workers.Count;
        var layers = workers.Select(w => w.Grant.Subtask.ExecutionSpec!.Language!).OrderBy(s => s.Index).ToArray();
        if (fixture == null) Check(layers.Sum(s => s.LayerCount) == 30, "no missing layer");
        else
        {
            await fixture.PrepareAsync(job, workers, _cacheMiB * MiB, ct);
            Check(fixture.AssignedBytes == plan.TotalModelBytes, "complete physical coverage including shared vectors");
        }
        Console.WriteLine($"Assigned {count} workers, layers {string.Join("/", layers.Select(s => s.LayerCount))}, " +
            $"MiB {string.Join("/", layers.Select(s => s.PeakBytes / MiB))}.");
        var receipts = await Task.WhenAll(workers.Select(w => RunWorkerAsync(w.User, w.Grant)));
        Check(receipts.DistinctBy(r => r.ProcessId).Count() == count, "separate processes");
        if (_gpu && job.Type == TaskType.Train && count == _hubs.Count - 1)
            Check(receipts.Sum(r => r.GpuBackwardCalls) > 0, "native GPU gradients");
        Check(receipts.Sum(r => r.Bytes) == (fixture?.AssignedBytes ?? 269030016) &&
            receipts.Select(r => r.Positions).Distinct().Count() == 1, "full coverage");
        if (direct) Check(receipts.Sum(r => r.DirectLinks) == (workers.Count - 1) * 2, "direct transfer");
        var completed = await ApiAsync<SubtaskDto[]>($"/api/tasks/{created.Id:D}/subtasks", null);
        if (failFollower)
        {
            // History keeps the failed attempt. Its healthy peers were paused and resumed.
            var old = completed.Single(s => s.Status == SubtaskStatus.Failed);
            Check(old.Id == failedAssignment && old.CostUsd.GetValueOrDefault() == 0, "failed rank has no charge");
            completed = completed.Where(s => s.Status != SubtaskStatus.Failed).ToArray();
        }
        Check(completed.Length == workers.Count && completed.All(s => s.Status == SubtaskStatus.Completed), "settled group");
        if (job.Type == TaskType.Train || fixture != null)
        {
            var receipt = await ApiAsync<TestHost.ComputeLeaseProbe.TrainingReceipt>($"/api/tasks/{created.Id:D}/receipt", null);
            TestHost.ComputeLeaseProbe.VerifyLanguage(created, receipt, job.MaxTrainingSteps,
                job.MaxCostUsd, workers.Select(w => w.Grant));
            if (fixture != null && target == RunTarget.Mixed && workers.Count == 1)
            {
                var line = receipt.Lines.Single();
                var crossed = receipt with
                {
                    ChargedUsd = "0", Lines = [line with { OwnDevice = !line.OwnDevice, ChargedUsd = "0" }]
                };
                try
                {
                    TestHost.ComputeLeaseProbe.VerifyLanguage(created, crossed, job.MaxTrainingSteps,
                        job.MaxCostUsd, workers.Select(w => w.Grant));
                    throw new InvalidOperationException("The wrong owner was accepted on a Mixed receipt.");
                }
                catch (InvalidDataException) { }
            }
            if (job.Type == TaskType.Train)
                Console.WriteLine($"PASS LoRA {target} bound to the accepted training quote.");
            else
                Console.WriteLine($"PASS decoder {target} settled within the token ceiling on observed grants only.");
        }
        if (fixture != null) await fixture.VerifyAsync(job, completed, receipts, direct, failFollower, ct);
        Check(_results.ContainsKey(job.TaskId) && _closed.ContainsKey(job.TaskId), "live events");
        if (failFollower)
            Console.WriteLine($"PASS native {job.Type} {target} owner offline during retry, old tickets refused, failed rank uncharged.");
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
            if (_paged) Check(usage.GetProperty("promptTokens").GetInt32() > 1800, "complete long prompt");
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
        return new(created.Id, text, initial, loss, version, bytes, completed.Length == 1 ? leader.Id : null);
    }

    private int WorkerMiB(string user)
    {
        // The pinned Qwen checkpoint uses BF16. A single worker fits its native
        // weights while leaving room for the coordinator and SQL on a laptop.
        if (_tools) return 1664;
        if (_paged) return 336;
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
            Enabled = true, MemoryMiB = WorkerMiB(user), CacheMiB = _cacheMiB, Threads = _tools ? 2 : 1, ContextTokens = 32768,
            ProjectionDevice = _gpu && user == "local-provider-1" ? "directx" : "cpu", DirectXMiB = 128,
            MaxSeconds = int.TryParse(Environment.GetEnvironmentVariable("INFINITEGPU_CLUSTER_TEST_MINUTES"), out int minutes)
                && minutes > 0 ? checked(minutes * 60) : 240, DirectConnections = direct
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
            var result = await node.RunAsync(grant, identity.Issue(Account(user)), (_, _) => Task.CompletedTask, ct);
            if (_gpu && user == "local-provider-1")
            {
                Check(result.GpuForwardCalls > 0, "native GPU calls");
                Console.WriteLine($"PASS DirectX pid {result.ProcessId}, projections {result.GpuForwardCalls}, gradients {result.GpuBackwardCalls}.");
            }
            var inventory = node.CachedModels(ct);
            var prefix = LanguageStageDto.CachePrefix(stage.Model, stage.Revision);
            if (fixture != null && stage.Count > 1)
                prefix = LanguageStageDto.CacheRoot(stage.Model, stage.Revision) + "tensor-";
            if (_phases)
                Check(!inventory.Contains(LanguageStageDto.CacheKey(stage.Model, stage.Revision, 0, 30)),
                    "never advertise the complete model on an undersized volume");
            else Check(inventory.Any(k => k.StartsWith(prefix, StringComparison.Ordinal)), "current model in inventory");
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
