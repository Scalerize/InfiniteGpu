using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Speech;
using FeatureMatrixFile = InfiniteGPU.Compute.Models.FeatureMatrixFile;
using InfiniteGPU.Compute.Storage;
using InfiniteGPU.Contracts;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Desktop.Services;

public sealed partial class BackgroundWorkService
{
    private bool DirectActivationsEnabled => _preferences.Direct && _settings.Language.DirectConnections;

    private async Task<SubmitResultDto?> ExecutePipelineAsync(ExecutionRequestedDto requestDto, ITaskHub taskHub,
        string auth, ExecutionHeartbeat heartbeat, CancellationToken stop)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var subtask = requestDto.Subtask;
        var leaseId = requestDto.LeaseId;
        var direct = new ActivationClient(taskHub, _httpClient.BaseAddress!, () => DirectActivationsEnabled,
            _settings.Language.StunServers, TimeSpan.FromSeconds(_settings.TransferSeconds),
            TimeSpan.FromSeconds(_settings.RetrySeconds));
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop);
        lifetime.CancelAfter(TimeSpan.FromSeconds(_settings.Language.MaxSeconds));
        var ct = lifetime.Token;
        var job = JsonSerializer.Deserialize<PipelineParameters>(subtask.ParametersJson, SerializerOptions)
            ?? throw new InvalidDataException("A model signature is required.");
        var spec = job.Pipeline;
        var limits = spec.Limits ?? new PipelineRuntimeLimits();
        Validator.ValidateObject(limits, new ValidationContext(limits), validateAllProperties: true);
        long ram = subtask.ResourceRequirements?.RamBytes ?? 0;
        if (spec.Adapter != null && (spec.Runtime != PipelineBundle.ComponentRuntime ||
                !ComponentSelection.Pinned(spec.Adapter, spec.ComponentPins, limits.PinnedComponents)) ||
            spec.Runtime is not (PipelineBundle.Runtime or PipelineBundle.ComponentRuntime) ||
            ram <= 0 || ram > _language.MemoryBytes || spec.Outputs.Length != 1)
            throw new InvalidDataException("The selected model does not match the lease or local limits.");
        ct.ThrowIfCancellationRequested();
        // Route the second prediction before opening a worker or fetching its weights.
        var route = await GuidanceSession.OpenAsync(direct, taskHub, requestDto, job,
            () => DirectActivationsEnabled, TimeSpan.FromSeconds(_settings.Language.MaxSeconds), ct);
        await using var guidance = route.Session;
        job = route.Job;
        using var worker = AppContainerWorker.StartPipeline(ram);
        using var kill = ct.Register(worker.Stop);
        // Keep private data out of logs even if a dependency emits a stack trace.
        var discard = worker.Error.CopyToAsync(Stream.Null, ct);
        var root = worker.TempDirectory;
        await heartbeat.ReportAsync(10, ct);
        if (job.Assembly is { } parts)
        {
            if (job.Partition != null || parts.Length == 0 || spec.Pipeline != "text-to-audio" ||
                parts.Sum(p => checked(p.Bytes - PcmWave.HeaderSize)) + PcmWave.HeaderSize > (long)limits.MaxOutputMiB << 20)
                throw new InvalidDataException("Unexpected passage assembly.");
            await Parallel.ForEachAsync(Enumerable.Range(0, parts.Length),
                new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = 3 },
                async (i, token) => await DownloadBoundaryAsync(parts[i], subtask.TaskId, "audio", "wav",
                    Path.Combine(root, $"input.{i}.wav"), (long)limits.MaxOutputMiB << 20, auth, token));
        }
        else
        {
            // Establish the link immediately. A cold weight cache must not consume the ICE deadline.
            await Task.WhenAll(StageInputsAsync(), StagePipelineAsync(job, root, limits, ram, ct));

            async Task StageInputsAsync()
            {
                if (job.GuidanceSeat is { Negative: true }) return;
                long limit = (long)limits.MaxActivationMiB << 20;
                if (job.Partition is not { } partition || partition.Join == null && partition.Input == null)
                {
                    if (requestDto.ActivationLinks != null) throw new InvalidDataException("Unexpected activation.");
                    await StageMediaAsync(job, root, auth, ct);
                    return;
                }
                PipelineActivation[] inputs = partition.Join ?? [partition.Input!];
                if (inputs.Length == 0 || inputs.Sum(p => p.Bytes) > limit)
                    throw new InvalidDataException("Activation group exceeds its limit.");
                string name = partition is { Index: 1, Window: { } branch }
                    ? PipelinePartition.OutputName(branch.Index, branch.Count) : "activation";
                foreach (var part in inputs) ValidateBoundary(part, subtask.TaskId, name, "igpa", limit);
                string PathFor(int i) => Path.Combine(root, partition.Join == null ? "input.activation" : $"input.{i}.activation");
                var received = await direct.ReceiveInputsAsync(requestDto, inputs, PathFor, ct);
                await Parallel.ForEachAsync(Enumerable.Range(0, inputs.Length).Where(i => !received[i]),
                    new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = 3 },
                    async (i, token) => await _artifacts.DownloadVerifiedAsync(inputs[i], PathFor(i), auth, token));
            }
        }
        await heartbeat.ReportAsync(50, ct);
        var start = Stopwatch.GetTimestamp();
        var adapter = _language.PipelineAdapter(_preferences.Accelerators);
        using var response = await PipelineWorkerChannel.RunAsync(worker.Input, worker.Output, job, _language.Threads,
            SerializerOptions, guidance, ct, adapter);
        await worker.Process.WaitForExitAsync(ct);
        await discard;
        var elapsed = Stopwatch.GetElapsedTime(start).TotalSeconds;
        var result = response.RootElement;
        if (worker.Process.ExitCode != 0 || !result.GetProperty("ok").GetBoolean())
        {
            string? code = result.TryGetProperty("error", out var error) ? error.GetString() : null;
            throw new InvalidDataException(code switch
            {
                "guidance_transport_unavailable" => "Paired guidance requires a direct prediction channel.",
                "unsupported_model" => "Unsupported model configuration in the offline C# runtime.",
                "memory_budget" => "Insufficient memory for this model stage.",
                "invalid_pipeline_input" => "Invalid model input, weights or configured pipeline limits.",
                _ => "The offline model could not produce a result."
            });
        }
        double active = result.GetProperty("seconds").GetDouble();
        if (!double.IsFinite(active) || active < 0 || active > elapsed)
            throw new InvalidDataException("Invalid inference duration.");
        long acceleratorBytes = 0;
        if (result.TryGetProperty("accelerator", out var usage))
        {
            long workspace = job.Partition is { } assignment
                ? assignment.Stages[assignment.Index].MatrixWorkspaceBytes : job.MatrixWorkspaceBytes;
            var projection = usage.Deserialize<ProjectionUsage>(SerializerOptions);
            if (adapter == null || workspace <= 0 || workspace > ram ||
                projection is not { ForwardCalls: >= 0, BackwardCalls: 0, MatrixBytes: >= 0 } ||
                projection.MatrixBytes > projection.ReservedBytes ||
                projection.ReservedBytes > ProcessBudget.ProjectionBytes(ram, ram - workspace, adapter.BudgetBytes))
                throw new InvalidDataException("Invalid projection report.");
            if (projection is { Recovered: false, ForwardCalls: > 0 }) acceleratorBytes = projection.ReservedBytes;
        }
        long working = worker.PeakBytes;
        await heartbeat.ReportAsync(90, ct);
        var metrics = new ExecutionMetricsDto
        {
            Device = "cpu", ComputeSeconds = active, DurationSeconds = active, WorkingBytes = working,
            AcceleratorBytes = acceleratorBytes,
            MemoryGBytes = working / 1073741824d,
            InputUnits = result.TryGetProperty("inputUnits", out var input) ? input.GetInt32() : 0,
            OutputUnits = result.TryGetProperty("outputUnits", out var generated) ? generated.GetInt32() : 0
        };
        if (job.GuidanceSeat is { Negative: true })
        {
            if (guidance == null || result.GetProperty("format").GetString() != "guidance")
                throw new InvalidDataException("A guidance partner cannot produce a model artifact.");
            await guidance.ConfirmAsync(taskHub, leaseId, metrics, ct, heartbeat.StopRenewingAsync,
                TimeSpan.FromSeconds(_settings.HeartbeatSeconds));
            return null;
        }
        bool boundary = job.Partition is { } p && p.Index + 1 < p.Stages.Length;
        int count = result.TryGetProperty("windows", out var windows) ? windows.GetInt32() : 1;
        int maximum = job.Partition is { Index: 0, Stages.Length: >= 3 } split ? split.MaxWindows : 1;
        if (count < 1 || count > maximum) throw new InvalidDataException("Invalid parallel outputs.");
        var outputs = new PipelineOutput[count];
        long outputLimit = (long)(boundary ? limits.MaxActivationMiB : limits.MaxOutputMiB) << 20;
        if (count > 1 && Enumerable.Range(0, count).Sum(i => new FileInfo(Path.Combine(root, $"result.{i}.bin")).Length) > outputLimit)
            throw new InvalidDataException("Combined activations exceed their limit.");
        if (requestDto.ActivationLinks != null)
            await direct.WaitForCommitAsync(subtask.Id, leaseId, ct);
        var files = boundary ? new ActivationFile[count] : null;
        if (files != null)
        {
            if (result.GetProperty("format").GetString() != "igpa") throw new InvalidDataException("Invalid boundary.");
            await Parallel.ForEachAsync(Enumerable.Range(0, count),
                new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = 3 }, async (i, token) =>
                {
                    var name = PipelinePartition.OutputName(i, count);
                    var path = Path.Combine(root, count == 1 ? "result.bin" : $"result.{i}.bin");
                    await using var file = ActivationClient.Open(path);
                    if (file.Length < 1 || file.Length > outputLimit) throw new InvalidDataException("Invalid activation size.");
                    var hash = Convert.ToHexString(await SHA256.HashDataAsync(file, token));
                    files[i] = new(path, file.Length, hash);
                    outputs[i] = new(name, "Binary", FileUrl: ArtifactReference.Create(subtask.TaskId, subtask.Id,
                        TaskUploadFileType.Output, name, "igpa"), Format: "igpa", Sha256: hash, Bytes: file.Length);
                });
        }
        else
            outputs[0] = await PipelineOutputAsync(subtask, spec.Outputs[0], result, root, outputLimit, auth, ct,
                FeatureMatrixFile.Supports(spec.Pipeline));

        var report = new SubmitResultDto
        {
            SubtaskId = subtask.Id, LeaseId = leaseId, CompletedAtUtc = DateTimeOffset.UtcNow, Outputs = outputs,
            Metrics = metrics
        };
        if (guidance != null) await guidance.SealAsync(ct);
        if (files != null && await direct.SendAsync(report, files, async (i, token) =>
        {
            await using var file = ActivationClient.Open(files[i].Path);
            if (file.Length != files[i].Bytes) throw new InvalidDataException("Activation size changed.");
            await UploadPipelineAsync(subtask, outputs[i].TensorName, "igpa", file, auth, token);
        }, ct)) return null;
        return report;
    }

    private async Task StagePipelineAsync(PipelineParameters job, string root, PipelineRuntimeLimits limits, long ram,
        CancellationToken ct)
    {
        var spec = job.Pipeline;
        var read = new HubReadPolicy(limits.MaxHeaderMiB << 20, limits.MaxMetadataMiB << 20, limits.MaxHubFiles,
            limits.PinnedComponents);
        var policy = spec.Runtime == PipelineBundle.ComponentRuntime
            ? ComponentSelection.Replay(read, spec.ComponentPins, spec.Adapter, spec.CheckpointHeaders)
            : read.ForWorker(spec.CheckpointHeaders);
        int? plannedBlocks = job.Partition?.ValidateStages();
        using var hub = new HubClient();
        var bundle = (await hub.InspectAsync(spec.Model, spec.Revision, ct, policy))
            .ForAssignment(spec.Pipeline, spec.MaxNewTokens, plannedBlocks, spec.Runtime);
        ComponentSelection.Check(spec.ComponentPins, bundle.ComponentPins, spec.Adapter, bundle.Adapter);
        if (!bundle.SupportsAssignment(spec.Pipeline, spec.Runtime) || bundle.Revision != spec.Revision ||
            bundle.Bytes != spec.ModelBytes || bundle.Network == null ||
            spec.Runtime == PipelineBundle.ComponentRuntime && bundle.ComponentPins.Count != (spec.ComponentPins?.Count ?? 0))
            throw new InvalidDataException("Model no longer matches pinned revision.");
        var network = bundle.Network;
        var range = new LayerRange(0, network.Blocks);
        if (job.Partition is { } partition)
        {
            if ((uint)partition.Index >= (uint)partition.Stages.Length ||
                partition.MaxWindows < 1 || partition.MaxWindows > limits.MaxParallelWindows ||
                partition.MaxWindows > 1 && (!network.IndependentWindows(spec.Pipeline) || partition.Stages.Length < 3) ||
                partition.Window is { } window && (window.Index < 0 || window.Index >= window.Count ||
                    window.Count > partition.MaxWindows || partition.Index == 0 || partition.Index == partition.Stages.Length - 1) ||
                partition.Join is { } join && (partition.Input != null || partition.Window != null ||
                    partition.Index != partition.Stages.Length - 1 || join.Length < 2 || join.Length > partition.MaxWindows) ||
                (partition.Index == 0 || job.GuidanceSeat is { Negative: true }) !=
                    (partition.Input == null && partition.Join == null))
                throw new InvalidDataException("Invalid partition index or activation.");
            var stage = partition.Stages[partition.Index];
            GuidanceSession.VerifyStage(bundle, stage, spec.Pipeline, limits);
            if (plannedBlocks != network.Blocks || stage.MemoryBytes != ram)
                throw new InvalidDataException("Stage and memory reservation differ.");
            range = new LayerRange(stage.First, stage.Count)
            {
                Section = stage.Tensor is { } t ? new(t.Attention, t.First, t.Count, t.Total) : null
            };
        }
        string model = Directory.CreateDirectory(Path.Combine(root, "model")).FullName;
        long start = Stopwatch.GetTimestamp();
        long bytes = await TensorCache.StagePipelineAsync(_language.CacheDirectory, _language.CacheBytes,
            bundle, range, model, token => hub.MaterializeAsync(bundle, range, policy, model, token), ct);
        if (bytes == 0) return;
        _transfers.Record(false, bytes, Stopwatch.GetElapsedTime(start));
    }

    private Task DownloadBoundaryAsync(PipelineActivation part, Guid taskId, string name, string format,
        string path, long limit, string auth, CancellationToken ct)
    {
        ValidateBoundary(part, taskId, name, format, limit);
        return _artifacts.DownloadVerifiedAsync(part, path, auth, ct);
    }

    private static ArtifactAddress ValidateBoundary(PipelineActivation part, Guid taskId, string name, string format, long limit)
    {
        if (!ArtifactReference.TryParse(part.FileUrl, out var file) || file.TaskId != taskId ||
            file.FileType != TaskUploadFileType.Output || file.InputName != name || file.FileExtension != format ||
            part.Sha256.Length != 64 || !part.Sha256.All(char.IsAsciiHexDigit) || part.Bytes < 1 || part.Bytes > limit)
            throw new InvalidDataException("Unexpected intermediate artifact.");
        return file;
    }

    private async Task StageMediaAsync(PipelineParameters job, string root, string auth, CancellationToken ct)
    {
        foreach (var field in job.Pipeline.Inputs)
        {
            string kind = field.Kind == "binary" && field.Name == "video" ? "video" : field.Kind;
            if (kind is not ("image" or "audio" or "video") || !job.Inputs.TryGetValue(field.Name, out var value)) continue;
            var reference = value.GetString();
            if (!ArtifactReference.TryParse(reference, out var file) || file.FileType != TaskUploadFileType.Input ||
                file.InputName != field.Name) throw new InvalidDataException("Unexpected file input.");
            await _artifacts.DownloadMediaAsync(reference!, Path.Combine(root, "input." + kind), field.MaxBytes,
                auth, ct).ConfigureAwait(false);
            job.Inputs[field.Name] = JsonSerializer.SerializeToElement(true);
        }
    }


    private sealed record PipelineOutput(string TensorName, string PayloadType,
        string? Payload = null, string? FileUrl = null, string? Format = null, string? Sha256 = null, long? Bytes = null);

    private async Task<PipelineOutput> PipelineOutputAsync(SubtaskDto subtask, ModelField target, JsonElement result,
        string directory, long maxOutputBytes, string auth, CancellationToken ct, bool matrixOutput)
    {
        if (target.Kind == "text")
            return new PipelineOutput(target.Name, "Text", result.GetProperty("text").GetString()
                ?? throw new InvalidDataException("Missing text output."));
        var path = Path.Combine(directory, "result.bin");
        string format;
        bool featureFile = matrixOutput && target.Kind == "json" && !result.TryGetProperty("json", out _) &&
            result.TryGetProperty("format", out var encoding) && encoding.GetString() == "json";
        if (target.Kind == "json")
        {
            if (!featureFile)
            {
                var json = result.GetProperty("json").GetRawText();
                if (JsonSerializer.SerializeToUtf8Bytes(json).Length < FeatureMatrixFile.InlineBytes)
                    return new PipelineOutput(target.Name, "Json", json);
                await File.WriteAllTextAsync(path, json, new UTF8Encoding(false), ct);
            }
            format = "json";
        }
        else
        {
            format = result.GetProperty("format").GetString() ?? "";
            if (format is not ("wav" or "png" or "mp4" or "avi" or "ply") || format != target.Format)
                throw new InvalidDataException("Unexpected output format.");
        }
        await using var file = ActivationClient.Open(path);
        long length = file.Length;
        if (length == 0 || length > maxOutputBytes) throw new InvalidDataException("Unexpected output size.");
        string sha256 = featureFile ? (await FeatureMatrixFile.InspectAsync(file, maxOutputBytes, ct)).Sha256
            : Convert.ToHexString(await SHA256.HashDataAsync(file, ct));
        file.Position = 0;
        var uri = await UploadPipelineAsync(subtask, target.Name, format, file, auth, ct);
        return new PipelineOutput(target.Name, "Binary", FileUrl: uri, Format: format, Sha256: sha256, Bytes: length);
    }

    private async Task<string> UploadPipelineAsync(SubtaskDto subtask, string name, string format, FileStream file,
        string auth, CancellationToken ct)
    {
        var upload = await RequestUploadUrlAsync(subtask.TaskId, subtask.Id, name, format,
            TaskUploadFileType.Output, auth, ct).ConfigureAwait(false);
        if (!ArtifactReference.IsFor(upload.BlobUri, subtask.TaskId, subtask.Id, TaskUploadFileType.Output, name, format)
            || !Uri.TryCreate(upload.UploadUri, UriKind.Absolute, out var address) || !_artifacts.IsStorage(address))
            throw new InvalidDataException("Unexpected artifact destination.");
        var length = file.Length;
        using var content = new StreamContent(file);
        content.Headers.ContentType = new MediaTypeHeaderValue(format switch
        { "wav" => "audio/wav", "png" => "image/png", "json" => "application/json", "mp4" => "video/mp4", "avi" => "video/x-msvideo", _ => "application/octet-stream" });
        content.Headers.Add("x-ms-blob-type", "BlockBlob");
        var start = Stopwatch.GetTimestamp();
        using var reply = await _httpClient.PutAsync(upload.UploadUri, content, ct);
        reply.EnsureSuccessStatusCode();
        _transfers.Record(true, length, Stopwatch.GetElapsedTime(start));
        return upload.BlobUri;
    }
}
