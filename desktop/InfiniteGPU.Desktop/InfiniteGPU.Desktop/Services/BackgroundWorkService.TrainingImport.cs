using System;
using System.IO;
using System.Linq;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services.Partitioning;

namespace InfiniteGPU.Desktop.Services;

internal sealed record TrainingImport(Guid TaskId, Guid? SubtaskId, int MaxModelMiB, bool Personal,
    TrainingObjective Objective, string? SourceSha256, bool Partition = false, bool TensorParallel = false,
    HubTrainingSource? Hub = null, int MaxExternalModelGiB = 0, ModuleCheckpoint? Checkpoint = null)
{
    [JsonIgnore] internal long ExternalBytes => (long)Math.Clamp(MaxExternalModelGiB, 0, 512) << 30;
    [JsonIgnore] internal bool Local { get; init; }
    [JsonIgnore] internal LocalModuleBundle? ApprovedProgram { get; init; }
}
internal sealed record PreparedTraining(OnnxSignature Signature, string SourceSha256, string? ModelUrl = null,
    string? OptimizerModelUrl = null, string? CheckpointUrl = null, CapturedSgdDto? CapturedSgd = null,
    TrainingObjective? Objective = null, string? Revision = null, string? BaseModel = null, long? FrozenBytes = null);

public sealed partial class BackgroundWorkService
{
    // One active preparation per window. No temporary model or checkpoint persists across accounts.
    private TrainingDraft? _preparedTraining;

    internal async Task<PreparedTraining> PrepareTrainingAsync(string? path, TrainingImport request, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        string? Identity() => Volatile.Read(ref _authToken);
        string auth = Identity() ?? throw new InvalidOperationException("Sign in first.");
        if (request.TaskId == Guid.Empty || request.SubtaskId == Guid.Empty || request.Objective == null ||
            request.MaxModelMiB <= 0 || (request.Hub == null && !request.Local) != (path != null) ||
            request.Local && request.Hub != null || !request.Local && request.Checkpoint != null ||
            path != null && !Path.GetExtension(path).Equals(".onnx", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Invalid training import.");

        long limit = Math.Min((long)Math.Min(_settings.MaxArtifactMiB, request.MaxModelMiB) << 20,
            OnnxPackageDto.MaxGraphBytes);
        using var remote = request.Hub == null && request.Checkpoint == null ? null : CreateGraphClient();
        var source = await TrainingMaterial.ReadAsync(remote, path, request, limit, ct).ConfigureAwait(false);
        string digest = source.Digest;
        string key = TrainingDraft.CacheKey(source, request.TaskId, auth, AppContainerWorker.CaptureDigest);
        var draft = Volatile.Read(ref _preparedTraining);
        if (draft?.Key != key || TimeProvider.System.GetElapsedTime(draft.Created) >= TimeSpan.FromMinutes(30))
        {
            Volatile.Write(ref _preparedTraining, null);
            draft = await TrainingDraft.CreateAsync(key, source, request, remote, limit, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (auth != Identity()) throw new OperationCanceledException();
            Volatile.Write(ref _preparedTraining, draft);
        }

        draft.CheckLimits(request, source, limit);
        ct.ThrowIfCancellationRequested();
        if (auth != Identity()) throw new OperationCanceledException();
        if (request.SubtaskId is not { } id)
            return new(draft.Signature, digest, Objective: draft.Objective, Revision: source.Hub?.Revision ?? source.Checkpoint?.Revision,
                BaseModel: source.Hub?.BaseModel, FrozenBytes: draft.Plan.Weights?.WeightBytes);
        if (request.Objective.Kind != draft.Objective.Kind || request.Objective.Output != draft.Objective.Output ||
            request.Objective.Target != draft.Objective.Target || request.Objective.Parameters == null ||
            !request.Objective.Parameters.SequenceEqual(draft.Objective.Parameters))
            throw new InvalidDataException("Review the selected parameters before training.");
        // Upload only after the user launches the reviewed request, with a fresh artifact directory for retries.
        var uploader = new ModelUploader(_httpClient, _artifacts, request.TaskId, id, request.Personal, auth, Identity);
        Task<string> Upload(byte[] bytes, string name, string extension) =>
            uploader.UploadAsync(new MemoryStream(bytes, writable: false), name, extension, ct);
        string model = await Upload(draft.Files.Training, "model", "onnx").ConfigureAwait(false);
        string optimizer = await Upload(draft.Files.Optimizer, "optimizer", "onnx").ConfigureAwait(false);
        string checkpoint = await Upload(draft.Files.Checkpoint, "checkpoint", "ckpt").ConfigureAwait(false);
        var planFiles = !request.Partition ? null : draft.Plan with
        {
            TrainingUrl = model, TensorParallel = request.TensorParallel,
            ProgramUrl = await Upload(draft.Program, "program", "onnx").ConfigureAwait(false),
            ManifestUrl = await Upload(draft.Manifest, "manifest", "json").ConfigureAwait(false)
        };
        return new(draft.Signature, digest, model, optimizer, checkpoint, planFiles);
    }
}
