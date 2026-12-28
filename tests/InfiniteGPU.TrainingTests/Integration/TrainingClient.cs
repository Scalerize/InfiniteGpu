using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using InfiniteGPU.Contracts.Models;
using Microsoft.AspNetCore.SignalR.Client;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.Desktop.Services.Training;

namespace InfiniteGPU.TrainingTests.Integration;

/// <summary>A headless desktop client for authenticated HTTP transfers, SignalR leases and the real training worker.</summary>
internal sealed class TrainingClient : IAsyncDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };
    private sealed record Upload(string BlobUri, Uri UploadUri);
    private readonly string _token;
    private readonly HttpClient _http;
    private readonly ArtifactClient _artifacts;
    private readonly InputParsingService _parser;
    private readonly TrainingWorkerPool _pool = new(TimeSpan.FromSeconds(45), 96L * 1024 * 1024);
    internal int Starts => _pool.ProcessStarts;
    internal int Reuses => _pool.SessionReuses;
    public string User { get; }
    public HubConnection Hub { get; }

    public TrainingClient(Uri host, string user, string token)
    {
        if (!host.IsLoopback) throw new InvalidOperationException("Integration tests are loopback-only.");
        _token = token;
        User = user;
        _http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false }) { BaseAddress = host };
        var settings = new ExecutionSettings
        {
            TransferSeconds = 20, LocalStoragePort = host.Port, MaxArtifactMiB = 1, MaxInputMiB = 1
        };
        _artifacts = new ArtifactClient(_http, settings);
        _parser = new InputParsingService(_artifacts, new TokenizerService(), settings);
        Hub = new HubConnectionBuilder().WithUrl(new Uri(host, $"/taskhub?deviceIdentifier={user}-pc"),
            options => options.AccessTokenProvider = () => Task.FromResult<string?>(_token)).Build();
    }

    public async Task<T> ApiAsync<T>(string reference, object? body, CancellationToken token)
    {
        using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, reference);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        if (body is not null) request.Content = JsonContent.Create(body, options: Json);
        using var response = await _http.SendAsync(request, token);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Local API {reference.Split('?')[0]} returned {response.StatusCode}.");
        return await response.Content.ReadFromJsonAsync<T>(Json, token) ?? throw new InvalidDataException("Empty API response.");
    }

    public async Task ExpectDeniedAsync(string reference, bool anonymous, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, reference);
        if (!anonymous) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        using var response = await _http.SendAsync(request, token);
        var expected = anonymous ? HttpStatusCode.Unauthorized : HttpStatusCode.Forbidden;
        if (response.StatusCode != expected)
            throw new InvalidOperationException($"Expected {expected} for unauthorized read, received {response.StatusCode}.");
    }

    public async Task<string> UploadAsync(Guid taskId, Guid subtaskId, TaskUploadFileType fileType, string inputName,
        string fileExtension, byte[] bytes, CancellationToken token)
    {
        var ticket = await ApiAsync<Upload>("/api/tasks/upload-url",
            new { taskId, subtaskId, fileType, inputName, fileExtension }, token);
        if (!ArtifactReference.IsFor(ticket.BlobUri, taskId, subtaskId, fileType, inputName, fileExtension) ||
            !ticket.UploadUri.IsLoopback || !_artifacts.IsStorage(ticket.UploadUri))
            throw new InvalidDataException("Invalid upload ticket.");
        using var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        content.Headers.Add("x-ms-blob-type", "BlockBlob");
        using var response = await _http.PutAsync(ticket.UploadUri, content, token);
        if (response.StatusCode != HttpStatusCode.Created)
            throw new InvalidOperationException($"Local storage rejected {inputName}, status {response.StatusCode}.");
        return ticket.BlobUri;
    }

    public Task<byte[]> DownloadAsync(string reference, CancellationToken token) =>
        _artifacts.DownloadModelAsync(reference, _token, token);

    public async Task JoinAsync(CancellationToken token)
    {
        await Hub.StartAsync(token);
        const long gib = 1L << 30;
        var hardware = new HardwareCapabilitiesDto
        {
            ProtocolVersion = HardwareCapabilitiesDto.ProfileProtocol, ExecutionProvider = "cpu",
            DeviceKind = ClientDeviceKind.Desktop, OperatingSystem = DeviceOperatingSystem.Windows,
            Engines = new(WorkerEngineProfileDto.Revision)
            {
                OnnxInference = true, OnnxTraining = true, AcceleratorsAllowed = false,
                Limits = new(16 * gib, 0, 64 * gib, null)
            },
            KernelRuntime = KernelRuntimeDto.Current,
            MaxConcurrentTasks = 1, CpuEstimatedTops = 4,
            TotalRamBytes = 16 * gib, AvailableRamBytes = 12 * gib,
            TotalDiskBytes = 64 * gib, AvailableDiskBytes = 48 * gib,
            NetworkDownloadMbps = 90, NetworkUploadMbps = 40, NetworkLatencyMs = 20
        };
        await Hub.InvokeAsync("JoinProfiledTasks", hardware, token);
    }

    public async Task<TrainingCheckpointReportDto> ExecuteAsync(ExecutionRequestedDto grant, bool replay, CancellationToken token)
    {
        var subtask = grant.Subtask;
        var spec = subtask.ExecutionSpec ?? throw new InvalidDataException();
        var config = spec.TrainConfig ?? throw new InvalidDataException();
        if (grant.LeaseId == Guid.Empty || grant.ProviderUserId != User || subtask.AssignedProviderId != User ||
            subtask.TaskType != TaskType.Train) throw new InvalidDataException("Wrong device lease.");
        Task ReportAsync(int progress, CancellationToken ct) =>
            Hub.InvokeAsync("ReportLeaseProgress", subtask.Id, grant.LeaseId, progress, ct);
        await ReportAsync(1, token);
        var model = await DownloadAsync(spec.OnnxModelUrl!, token);
        var optimizer = await DownloadAsync(spec.OptimizerModelUrl!, token);
        var started = Stopwatch.GetTimestamp();
        TrainingCheckpoint result;
        string slot;
        if (spec.RunMode == "training-aggregate")
        {
            result = await TrainingWorkerClient.AggregateAsync(model, optimizer, spec, DownloadAsync, ReportAsync, token, _pool);
            slot = "aggregate";
        }
        else
        {
            var shard = spec.Shard ?? throw new InvalidDataException("Missing training shard.");
            var checkpoint = await DownloadAsync(spec.CheckpointUrl!, token);
            var eval = await DownloadAsync(spec.EvalModelUrl!, token);
            var inputs = await _parser.BuildNamedInputsAsync(subtask.ParametersJson, token, _token);
            var targets = await _parser.BuildNamedOutputsAsync(subtask.ParametersJson, token, _token);
            result = await TrainingWorkerClient.TrainAsync(model, optimizer, checkpoint, eval, inputs, targets,
                config.Epochs!.Value, config.BatchSize ?? 0, config.GradientAccumulationSteps ?? 1, shard.Index,
                shard.Count, config.LearningRate, spec.TrainingRound, ReportAsync, token, _pool, DownloadAsync);
            slot = $"worker-{shard.Index}";
        }

        var fileUrl = await UploadAsync(subtask.TaskId, subtask.Id, TaskUploadFileType.CheckpointShard, slot, "ckpt",
            result.Checkpoint, token);
        var receipt = new SubmitResultDto
        {
            SubtaskId = subtask.Id, LeaseId = grant.LeaseId, CompletedAtUtc = DateTimeOffset.UtcNow,
            Metrics = new ExecutionMetricsDto { Device = "cpu", DurationSeconds = Stopwatch.GetElapsedTime(started).TotalSeconds },
            Outputs = new[] { new { tensorName = "updated_weights", fileUrl, payloadType = "Binary", format = "ckpt", training = result.Report } }
        };
        await Hub.InvokeAsync("SubmitResult", receipt, token);
        if (replay) await Hub.InvokeAsync("SubmitResult", receipt, token);
        return result.Report;
    }

    public async ValueTask DisposeAsync()
    {
        _pool.Dispose();
        await Hub.DisposeAsync();
        _http.Dispose();
    }
}
