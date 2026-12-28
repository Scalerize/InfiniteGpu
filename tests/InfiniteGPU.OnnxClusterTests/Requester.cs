using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Features.Pricing.Domain;
using InfiniteGPU.Backend.Features.Subtasks.Queries;
using InfiniteGPU.Contracts.Models;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.Desktop.Services.Inference;
using Status = InfiniteGPU.Contracts.Models.TaskStatus;

namespace InfiniteGPU.OnnxClusterTests;

internal sealed partial class Requester : IDisposable
{
    internal const decimal OpeningBalance = 100m;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };
    private sealed record Upload(string BlobUri, Uri UploadUri);
    private readonly string _token;
    private readonly string? _outsiderToken;
    private readonly string? _mixedOwner;
    private readonly ComputeGrants _grants;
    private bool Personal => _outsiderToken != null;
    private string TaskPath => Personal ? "/api/personal/tasks" : "/api/tasks";
    private readonly HttpClient _http;
    private readonly LocalHttp _transport;
    private readonly ArtifactClient _artifacts;

    public Requester(Uri host, int port, string token, ComputeGrants grants,
        string? outsiderToken = null, string? mixedOwner = null, RegionTrainingRecovery? recovery = null)
    {
        if (!host.IsLoopback || host.Host != "127.0.0.1") throw new InvalidOperationException("Local HTTP only.");
        _token = token;
        _outsiderToken = outsiderToken;
        _mixedOwner = mixedOwner;
        _grants = grants;
        _transport = new LocalHttp(host.Port, port);
        if (recovery != null) recovery.InnerHandler = _transport;
        _http = new HttpClient((HttpMessageHandler?)recovery ?? _transport) { BaseAddress = host };
        _artifacts = new ArtifactClient(_http, new ExecutionSettings
        {
            LocalStoragePort = port, TransferSeconds = 30, MaxArtifactMiB = 128, MaxInputMiB = 16
        });
    }

    private async Task ConnectAfterSubmissionAsync(Guid taskId, Func<Task>? connectProviders, CancellationToken ct)
    {
        if (connectProviders == null) return;
        var pending = await ApiAsync<SubtaskDto[]>($"/api/tasks/{taskId:D}/subtasks?take=100", null, ct);
        Check(pending is [{ Status: SubtaskStatus.Pending, ExecutionSpec.RunMode: "inference" }],
            "expected direct inference before the first PC connected");
        Console.WriteLine("Verified pending direct inference before provider registration.");
        await connectProviders();
    }

    public async Task VerifyAnonymousDeniedAsync(CancellationToken ct)
    {
        foreach (var route in new[] { "/api/tasks/my-tasks", "/api/subtasks/devices", "/api/subtasks/history" })
        {
            using var response = await _http.GetAsync(route, ct);
            Check(response.StatusCode == HttpStatusCode.Unauthorized, $"anonymous access was accepted on {route}");
        }
        if (!Personal) return;
        foreach (var route in new[] { "tasks/create", "tasks/upload-url", "tasks/training/quote",
            "tasks/language", "tasks/language/plan", "model-runs", "model-runs/quote" })
        {
            using var response = await _http.PostAsJsonAsync("/api/personal/" + route, new { }, ct);
            Check(response.StatusCode == HttpStatusCode.Unauthorized,
                $"Anonymous POST to /api/personal/{route} returned {(int)response.StatusCode}, expected 401.");
        }
    }

    private async Task VerifyProviderDashboardAsync(string user, string token, HashSet<Guid> completed, CancellationToken ct)
    {
        if (Personal || user == _mixedOwner)
        {
            var mine = await ApiAsync<ProviderDevicesPage>("/api/subtasks/devices", null, ct);
            var own = await ApiAsync<ProviderHistoryItem[]>("/api/subtasks/history?personal=true&take=100", null, ct);
            var network = await ApiAsync<ProviderHistoryItem[]>("/api/subtasks/history?personal=false&take=100", null, ct);
            Check(mine.Items.Count == (Personal ? 3 : 1) && mine.Items.All(d => !d.Connected && d.PersonalOnly) &&
                mine.Items.Sum(d => d.CompletedLast24Hours) == completed.Count && network.Length == 0 &&
                completed.SetEquals(own.Select(item => item.Id)) && own.All(item => item.Personal && item.CostUsd == 0),
                "private PCs, history scope or earnings differ from their leases");
            return;
        }
        var page = await ApiAsync<ProviderDevicesPage>($"/api/subtasks/devices?identifier={user}-pc", null, ct, token);
        Check(page.Next == null && page.Items is [{ IsCurrent: true, Connected: true,
            Measurements: { MetricsVersion: 2, CpuCores: 4, MemoryTotalGb: 16, StorageTotalGb: 64 } }],
            "the provider did not see its own PC and hardware measurements");
        var device = page.Items.Single();
        var history = await ApiAsync<ProviderHistoryItem[]>("/api/subtasks/history?take=100", null, ct, token);
        Check(device.CompletedLast24Hours == completed.Count && history.Length == completed.Count &&
            completed.SetEquals(history.Select(item => item.Id)) &&
            history.All(item => item.DeviceId == device.Id && !item.Personal && item.Status == SubtaskStatus.Completed),
            "the provider dashboard or history differed from its completed leases");
    }

    private async Task<T> ApiAsync<T>(string reference, object? body, CancellationToken ct, string? token = null,
        string? replayKey = null)
    {
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, reference);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token ?? _token);
        if (replayKey is not null) request.Headers.Add("Idempotency-Key", replayKey);
        if (body != null) request.Content = JsonContent.Create(body, options: Json);
        using var response = await _http.SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.BadRequest && reference.EndsWith("/tasks/create", StringComparison.Ordinal) &&
            response.Content.Headers.ContentType?.MediaType is "application/json" or "application/problem+json")
        {
            using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
            var root = json.RootElement;
            if (root.TryGetProperty("errors", out var fields))
                foreach (var field in fields.EnumerateObject())
                    foreach (var message in field.Value.EnumerateArray()) Explain(message.GetString());
            if (root.TryGetProperty("error", out var reason)) Explain(reason.GetString());

            static void Explain(string? error)
            {
                if (error is { Length: > 0 and <= 200 } && error.All(c =>
                    char.IsAsciiLetterOrDigit(c) || " '.,()-_".Contains(c)))
                    Console.WriteLine($"Request rejected — {error}");
            }
        }
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<T>(Json, ct) ?? throw new InvalidDataException("Empty API response.");
    }

    private async Task<string> UploadAsync(Guid taskId, Guid subtaskId, TaskUploadFileType fileType, string inputName,
        string fileExtension, byte[] bytes, CancellationToken ct, string? taskPath = null)
    {
        var ticket = await ApiAsync<Upload>((taskPath ?? TaskPath) + "/upload-url",
            new { taskId, subtaskId, fileType, inputName, fileExtension }, ct);
        Check(ArtifactReference.IsFor(ticket.BlobUri, taskId, subtaskId, fileType, inputName, fileExtension) &&
            _artifacts.IsStorage(ticket.UploadUri), "invalid upload ticket");
        await PutBlobAsync(ticket.UploadUri, bytes, ct);
        return ticket.BlobUri;
    }

    private async Task PutBlobAsync(Uri target, byte[] bytes, CancellationToken ct)
    {
        Check(_artifacts.IsStorage(target), "unexpected storage origin");
        using var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        content.Headers.Add("x-ms-blob-type", "BlockBlob");
        using var upload = await _http.PutAsync(target, content, ct);
        Check(upload.StatusCode == HttpStatusCode.Created, "storage rejected upload");
    }

    public async Task<FrontendProbe> RunAsync(ModelCase fixture, AppDbContext db,
        IReadOnlyDictionary<string, string> workerTokens, RateCard rates, FirstDownload download,
        bool templateApi, bool importMiniLm, Func<Task>? connectProviders, CancellationToken ct)
    {
        Guid uploadId = Guid.NewGuid(), initialSubtaskId = Guid.NewGuid();
        var terminal = new TaskCompletionSource<TaskDto>(TaskCreationOptions.RunContinuationsAsynchronously);
        int updates = 0;
        await using var hub = new HubConnectionBuilder().WithUrl(new Uri(_http.BaseAddress!, "taskhub"),
            options => options.AccessTokenProvider = () => Task.FromResult<string?>(_token)).Build();
        // The isolated account has exactly one task. An API caller learns its ID after dispatch can begin.
        hub.On<TaskDto>("TaskUpdated", _ => Interlocked.Increment(ref updates));
        void Complete(TaskDto task) => terminal.TrySetResult(task);
        hub.On<TaskDto>("TaskFailed", Complete);
        hub.On<TaskDto>("TaskCompleted", Complete);
        await hub.StartAsync(ct);

        var quote = await QuoteAsync(rates, ct);
        long start = Stopwatch.GetTimestamp();
        string modelUrl;
        if (importMiniLm || fixture.Pinned)
        {
            var import = fixture.Pinned
                ? new GraphImport(uploadId, "onnx-community/all-MiniLM-L6-v2-ONNX",
                    "aff7a1dc4e8a1ea593e6ea21e95c22ef0a25966f", "onnx/model.onnx", 1, Personal, 1)
                : new GraphImport(uploadId, "Xenova/all-MiniLM-L6-v2", "751bff37182d3f1213fa05d7196b954e230abad9",
                    "onnx/model_quantized.onnx", 48, Personal);
            var graph = await BackgroundWorkService.ImportGraphAsync(import, _http, _artifacts,
                new OnnxParsingService(), 48, () => _token, ct);
            if (!ArtifactReference.TryParse(graph.Model, out var address) || address.TaskId != uploadId ||
                graph.Revision != import.Revision || graph.File != import.File ||
                !graph.Signature.Inputs.Select(p => p.Name).ToHashSet().SetEquals(fixture.Files.Keys) ||
                !graph.Signature.Outputs.Select(p => p.Name).ToHashSet().SetEquals(fixture.Expected.Keys))
                throw new InvalidDataException("Incorrect imported graph or signature.");
            initialSubtaskId = address.SubtaskId;
            modelUrl = graph.Model;
        }
        else modelUrl = await UploadAsync(uploadId, initialSubtaskId, TaskUploadFileType.Model, "model", "onnx",
            fixture.Model, ct);
        var partitioning = fixture.Automatic ? null : new PartitioningOptionsDto
        {
            Enabled = true, TargetStageMemoryBytes = Personal ? 0 : fixture.TargetBytes, RequestedStageCount = ModelCase.Stages,
            MicroBatchCount = fixture.Batches
        };
        var api = templateApi ? await SubmitTemplateAsync(fixture, modelUrl, partitioning, quote, ct) : null;
        var studio = _mixedOwner != null ? await SubmitStudioAsync(fixture, modelUrl, quote, ct) : null;
        var taskId = api?.TaskId ?? studio?.TaskId ?? uploadId;
        if (Personal) quote = await SubmitPersonalAsync(fixture, taskId, modelUrl, partitioning, quote, ct);
        var created = api is null && studio is null && !Personal
            ? await SubmitDesktopAsync(fixture, taskId, initialSubtaskId, modelUrl, partitioning, ct)
            : await ApiAsync<TaskDto>($"/api/tasks/{taskId:D}", null, ct);
        Check(created.Personal == Personal && created.Mixed == (studio != null) && created.Id == taskId &&
            created.SubtasksCount == 1 && created.TemplateId == (api?.TemplateId ?? studio?.Studio) &&
            created.Synthetic == templateApi && created.ViaApi == templateApi, "compiler was not queued for this request");
        Console.WriteLine($"Submitted {fixture.Name}, {fixture.Batches} microbatches, " +
            (fixture.Automatic ? "automatic partitioning." : $"{ModelCase.Stages} requested stages."));
        await ConnectAfterSubmissionAsync(taskId, connectProviders, ct);
        await VerifyHoldAsync(created, quote, download, ct);
        TaskDto completed;
        try { completed = await terminal.Task.WaitAsync(TimeSpan.FromMinutes(fixture.Pinned ? 12 : 2), ct); }
        catch (TimeoutException)
        {
            await PrintDiagnosticsAsync(db, taskId, ct);
            throw;
        }
        if (completed.Status != Status.Completed) await PrintDiagnosticsAsync(db, taskId, ct);
        int expected = 1 + fixture.Batches * ModelCase.Stages;
        Check(completed.Personal == Personal && completed.Id == taskId && completed.Status == Status.Completed && completed.SubtasksCount == expected && updates > 0,
            "missing SignalR completions or updates");
        var jobs = await ApiAsync<SubtaskDto[]>($"/api/tasks/{taskId:D}/subtasks?take=100", null, ct);
        Check(jobs.Length == expected && jobs.Select(j => j.Id).Distinct().Count() == expected &&
            jobs.All(j => j.Status == SubtaskStatus.Completed && j.AssignedProviderId == null && j.DeviceId == null),
            "requester job list was incomplete or contained private identities");
        var leases = await VerifyAssignmentsAsync(db, taskId, workerTokens.Keys.ToArray(), fixture, jobs, ct);
        foreach (var (user, token) in workerTokens)
        {
            var completedIds = leases.Where(pair => pair.Value.ProviderUserId == user).Select(pair => pair.Key).ToHashSet();
            await VerifyProviderDashboardAsync(user, token, completedIds, ct);
        }
        Console.WriteLine("PASS provider measurements, 24-hour totals and per-account history for three registered devices.");
        var final = jobs.Where(j => j.ExecutionSpec?.Partition?.IsTerminal == true)
            .OrderBy(j => j.ExecutionSpec!.Shard!.Index).ToArray();
        Check(final.Length == fixture.Batches && final.Select(j => j.ExecutionSpec!.Shard!.Index)
            .SequenceEqual(Enumerable.Range(0, fixture.Batches)), "missing or repeated terminal batches");
        var probe = new FrontendProbe(taskId, fixture.Batches);
        var formerOwner = _outsiderToken ?? workerTokens[leases.Values.First(l => l.ProviderUserId != _mixedOwner).ProviderUserId];
        var receipt = await ReceiptAsync(taskId, ct);
        await VerifyDownloadsAsync(fixture, final, formerOwner, probe, ct);
        if (api != null) await VerifyApiResultsAsync(api, final, receipt, ct);
        if (studio != null) await VerifyStudioAsync(studio, final.Single(), ct);
        await VerifySettlementAsync(receipt, quote, rates, jobs, leases, workerTokens, download.Held, ct);
        Console.WriteLine($"PASS {fixture.Name}, {updates} SignalR updates, {expected} verified leases. " +
            $"Local submission through output verification: {Stopwatch.GetElapsedTime(start).TotalSeconds:F2}s.");
        return probe;
    }

    private async Task<TaskDto> SubmitDesktopAsync(ModelCase fixture, Guid taskId, Guid initialSubtaskId,
        string modelUrl, PartitioningOptionsDto? partitioning, CancellationToken ct, string? taskPath = null,
        KernelProfileDto? kernelProfile = null)
    {
        var bindings = new List<TaskDto.InferenceParametersDto.BindingDto>(fixture.Files.Count);
        foreach (var (tensorName, content) in fixture.Files)
        {
            var fileUrl = await UploadAsync(taskId, initialSubtaskId, TaskUploadFileType.Input, tensorName, "npy", content, ct, taskPath);
            bindings.Add(new() { TensorName = tensorName, FileUrl = fileUrl, PayloadType = InferencePayloadType.Binary });
        }
        var outputs = fixture.Expected.Keys.Select(tensorName =>
            new { tensorName, payloadType = InferencePayloadType.Binary, fileFormat = "npy" }).ToArray();
        return await ApiAsync<TaskDto>((taskPath ?? TaskPath) + "/create", new
        {
            taskId, initialSubtaskId, name = fixture.Name, type = TaskType.Inference, fillBindingsViaApi = false, modelUrl,
            inference = new { bindings, outputs }, partitioning,
            resources = kernelProfile == null ? null : new { kernelProfile }
        }, ct);
    }

    private static async Task PrintDiagnosticsAsync(AppDbContext db, Guid id, CancellationToken ct)
    {
        var jobs = await db.Subtasks.AsNoTracking().Where(s => s.TaskId == id)
            .Select(s => new { s.ShardIndex, s.Status, s.FailureReason }).ToListAsync(ct);
        foreach (var job in jobs) Console.WriteLine($"Batch {job.ShardIndex}: {job.Status} {job.FailureReason}");
    }

    internal sealed record Lease(Guid SubtaskId, Guid? ExecutionStageId, string ProviderUserId, Guid DeviceId,
        DateTime AcquiredAtUtc, DateTime? ReleasedAtUtc, string DeviceIdentifier, bool PersonalOnly);

    private static readonly Func<AppDbContext, Guid, IAsyncEnumerable<Lease>> ReadLeases =
        EF.CompileAsyncQuery((AppDbContext db, Guid taskId) =>
            db.ExecutionLeases.Where(l => l.Subtask.TaskId == taskId).OrderBy(l => l.AcquiredAtUtc).ThenBy(l => l.Id).Select(l =>
                new Lease(l.SubtaskId, l.Subtask.ExecutionStageId, l.ProviderUserId, l.DeviceId,
                    l.AcquiredAtUtc, l.ReleasedAtUtc, l.Device.DeviceIdentifier, l.Device.PersonalOnly)));

    private static async Task<Dictionary<Guid, Lease>> VerifyAssignmentsAsync(AppDbContext db, Guid taskId,
        string[] users, ModelCase fixture,
        SubtaskDto[] jobs, CancellationToken ct)
    {
        var plan = (await ReadPlans(db, taskId).ToArrayAsync(ct)).Single();
        Check(plan.Status == ExecutionPlanStatus.Completed && plan.Stages.Count == ModelCase.Stages &&
            plan.SourceModelSha256.Length == 64 &&
            plan.SourceModelSha256.Equals(fixture.Digest, StringComparison.OrdinalIgnoreCase) != fixture.Pinned,
            "compiler digest or graph");
        if (fixture.Automatic)
        {
            var roots = plan.Stages.Where(s => !s.IsTerminal).ToArray();
            Check(roots.Length == 2 && roots.All(s => s.PredecessorIndicesJson == "[]" &&
                s.ModelSizeBytes < fixture.Model.Length && s.EstimatedPeakMemoryBytes <= 43L << 20) &&
                Math.Abs(roots.Sum(s => s.ModelSizeBytes) - fixture.Model.Length) < 1024 &&
                plan.Stages.Single(s => s.IsTerminal).ModelSizeBytes < 1024,
                "expected two independent weight bands and a lightweight join");
        }
        var leases = await ReadLeases(db, taskId).ToArrayAsync(ct);
        var runs = leases.Where(l => l.ExecutionStageId != null).ToArray();
        Check(leases.Length == jobs.Length && leases.All(l => l.ReleasedAtUtc.HasValue) &&
            leases.Select(l => l.SubtaskId).ToHashSet().SetEquals(jobs.Select(j => j.Id)), "unreleased or duplicate leases");
        // DynamicQuantizeLinear requires the entire batch to share one set of scales. Only one
        // stage is runnable at any time for that fixture. The three-PC tests use independent rows.
        int devicesUsed = runs.Select(l => l.DeviceId).Distinct().Count();
        if (fixture.Batches == 1)
            Check(devicesUsed is >= 1 and <= 3 && runs.All(l => users.Contains(l.ProviderUserId)), "unexpected inference provider");
        else
            Check(runs.Select(l => l.ProviderUserId).ToHashSet().SetEquals(users) && devicesUsed == 3,
                "all three distinct providers must have run inference");
        foreach (var stage in plan.Stages)
            Check(runs.Count(l => l.ExecutionStageId == stage.Id) == fixture.Batches,
                "incomplete execution stage");
        var inference = jobs.Where(j => j.ExecutionSpec?.Partition != null).ToArray();
        var sources = inference.ToDictionary(j => j.ExecutionSpec!.Partition!.PartitionKey);
        var devices = runs.ToDictionary(l => l.SubtaskId, l => l.DeviceId);
        var coverage = inference.GroupBy(row => row.ExecutionSpec!.Shard!.Index).OrderBy(group => group.Key)
            .Select(group => group.Select(row => devices[row.Id]).Distinct().Count()).ToArray();
        Check(coverage.Length == fixture.Batches && (fixture.Batches == 1 || coverage.Max() >= 2), "no single input crossed provider processes");
        if (fixture.Name == "TinyStories")
            Check(coverage[0] >= 2 || coverage[^1] >= 2, "the example prompt did not cross provider processes");
        Console.WriteLine($"Distinct providers by microbatch: {string.Join(", ", coverage)}.");
        int files = 0, links = 0, remote = 0;
        foreach (var row in inference)
        {
            var partition = row.ExecutionSpec!.Partition!;
            if (!partition.IsTerminal)
            {
                Check(row.OutputArtifacts.Count > 0 && row.OutputArtifacts.All(a =>
                    a.FileFormat == "igt" && a.Sha256?.Length == 64 &&
                    ArtifactReference.IsFor(a.FileUrl, taskId, row.Id, TaskUploadFileType.Output, a.TensorName, "igt")),
                    "invalid activation output");
                files += row.OutputArtifacts.Count;
            }
            foreach (string key in partition.InputPartitionKeys)
            {
                var producer = sources[key];
                Check(producer.ExecutionSpec!.Shard!.Index == row.ExecutionSpec.Shard!.Index,
                    "crossed microbatch dependencies");
                links++;
                if (devices[producer.Id] != devices[row.Id]) remote++;
            }
        }
        Check(files > 0 && (fixture.Batches == 1 || remote > 0) && links >= fixture.Batches * (ModelCase.Stages - 1), "missing IGT transfers");
        Console.WriteLine($"{files} hashed IGT activations, {remote} of {links} dependencies crossed provider processes.");
        return leases.ToDictionary(l => l.SubtaskId);
    }

    private sealed record StageTrace(Guid Id, int Index, int TopologyLevel, bool IsTerminal,
        string ModelSha256, long ModelSizeBytes, long EstimatedPeakMemoryBytes, string InputNamesJson,
        string OutputNamesJson, string PredecessorIndicesJson);

    private sealed record PlanTrace(ExecutionPlanStatus Status, string SourceModelSha256, int MicroBatchCount,
        List<StageTrace> Stages);

    // Neither the private blob URI nor the submitter's metadata belongs in a test report.
    private static readonly Func<AppDbContext, Guid, IAsyncEnumerable<PlanTrace>> ReadPlans =
        EF.CompileAsyncQuery((AppDbContext db, Guid id) =>
            db.ExecutionPlans.Where(p => p.TaskId == id).OrderBy(p => p.CreatedAtUtc).ThenBy(p => p.Id)
                .Select(p => new PlanTrace(p.Status, p.SourceModelSha256, p.MicroBatchCount,
                    p.Stages.OrderBy(s => s.Index).Select(s => new StageTrace(s.Id, s.Index, s.TopologyLevel,
                        s.IsTerminal, s.ModelSha256, s.ModelSizeBytes, s.EstimatedPeakMemoryBytes, s.InputNamesJson,
                        s.OutputNamesJson, s.PredecessorIndicesJson)).ToList())));

    private async Task VerifyDownloadsAsync(ModelCase fixture, SubtaskDto[] ordered, string oldProviderToken,
        FrontendProbe probe, CancellationToken ct)
    {
        var first = ordered[0].OutputArtifacts.First().FileUrl!;
        using var request = new HttpRequestMessage(HttpMethod.Get, first);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", oldProviderToken);
        using var rejected = await _http.SendAsync(request, ct);
        Check(rejected.StatusCode == HttpStatusCode.Forbidden, "an expired worker lease could read requester results");

        foreach (var (name, reference) in fixture.Expected)
        {
            if (reference.Values is long[] tokens)
            {
                var ids = await DownloadRowsAsync<long>(name, reference, ordered, ct);
                Check(tokens.SequenceEqual(ids), $"Token identifiers or lengths differ for {name}.");
                Console.WriteLine($"Verified {name} [{string.Join(",", reference.Shape)}], max absolute error 0.");
                continue;
            }

            var expected = (float[])reference.Values;
            var combined = await DownloadRowsAsync<float>(name, reference, ordered, ct);
            float worst = 0;
            for (int i = 0; i < combined.Length; i++)
            {
                float difference = Math.Abs(combined[i] - expected[i]);
                if (!(difference <= 1e-4f * Math.Max(1f, Math.Abs(expected[i]))))
                    throw new InvalidOperationException($"Unexpected {name}[{i}], expected {expected[i]}, actual {combined[i]}.");
                worst = Math.Max(worst, difference);
            }
            probe.Add(name, reference.Shape, combined);
            Console.WriteLine($"Verified {name} [{string.Join(",", reference.Shape)}], max absolute error {worst:G6}.");
            if (fixture.Name == "TinyStories" && name == "logits")
            {
                const int vocabulary = 50257;
                foreach (int row in new[] { 0, fixture.Batches - 1 })
                {
                    int start = (row * 3 + 2) * vocabulary;
                    var next = Enumerable.Range(0, vocabulary).MaxBy(token => combined[start + token]);
                    Check(next == 640, "unexpected continuation");
                }
                Console.WriteLine("Once upon a -> time (token 640), verified first and last rows.");
            }
        }
    }

    private async Task<T[]> DownloadRowsAsync<T>(string name, ModelCase.Reference reference,
        SubtaskDto[] ordered, CancellationToken token) where T : unmanaged
    {
        int rowCount = 0, index = 0;
        var combined = new T[reference.Values.Length];
        foreach (var job in ordered)
        {
            var output = job.OutputArtifacts.Single(v => v.TensorName == name);
            Check(output.FileFormat == "npy" && output.PayloadType == InferencePayloadType.Binary &&
                ArtifactReference.IsFor(output.FileUrl, job.TaskId, job.Id, TaskUploadFileType.Output, name, "npy"),
                "invalid terminal artifact");
            var file = await _artifacts.DownloadAsync(output.FileUrl!, _token, token);
            TensorCodec.Verify(file, output.Sha256);
            var tensor = NumpyTensor.DecodeOwned(name, file).AsTensor<T>();
            int shard = job.ExecutionSpec!.Shard!.Index;
            long first = (long)reference.Shape[0] * shard / ordered.Length;
            long last = (long)reference.Shape[0] * (shard + 1) / ordered.Length;
            Check(tensor.Dimensions.Length > 0 && tensor.Dimensions[1..].SequenceEqual(reference.Shape.AsSpan(1)) &&
                first == rowCount && tensor.Dimensions[0] == last - first &&
                tensor.Length <= combined.Length - index, "output shape or assigned sample range changed");
            rowCount += tensor.Dimensions[0];
            foreach (T value in tensor) combined[index++] = value;
        }
        Check(rowCount == reference.Shape[0] && index == combined.Length, "lost or repeated output rows");
        return combined;
    }

    private static void Check(bool success, string reason)
    {
        if (!success) throw new InvalidOperationException(reason);
    }

    public void Dispose() => _http.Dispose();
}
