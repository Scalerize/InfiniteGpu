using System.Text.Json;
using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Features.Delegation.Infrastructure;
using ReviewKind = InfiniteGPU.Backend.Data.Entities.ReviewKind;
using InfiniteGPU.Backend.Features.Dispatch.Domain;
using InfiniteGPU.Backend.Features.Dispatch.Infrastructure;
using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Backend.Features.Artifacts.Infrastructure;
using InfiniteGPU.Contracts.Models;
using Microsoft.EntityFrameworkCore;

namespace InfiniteGPU.Backend.Shared.Services;

public interface ITaskUploadUrlService
{
    Task<TaskUploadUrlResult> GenerateUploadUrlAsync(string userId, Guid taskId, Guid subtaskId,
        TaskUploadFileType fileType, string inputName, string fileExtension, CancellationToken cancellationToken);
    Task<Uri> GenerateReadUrlAsync(string userId, Guid taskId, Guid subtaskId, TaskUploadFileType fileType,
        string inputName, string fileExtension, CancellationToken cancellationToken);
}

public sealed record TaskUploadUrlResult(string BlobUri, string UploadUri, DateTimeOffset ExpiresAtUtc);

public sealed class TaskUploadUrlService(TaskArtifactStorage storage, AppDbContext db, TimeProvider? time = null,
    RunContext? run = null)
    : ITaskUploadUrlService
{
    private sealed record Published(Guid Lease, string? Report);
    private sealed record Scope(string Owner, Guid? Lease, string? ActivationOfferJson, string? RegionSpec)
    {
        public Published? Artifact { get; init; }
    }

    // Blob keys are case-sensitive, even on databases with a case-insensitive default collation.
    private const string Exact = "Latin1_General_100_BIN2";
    private readonly TimeProvider _clock = time ?? TimeProvider.System;

    private static readonly Func<AppDbContext, Guid, string, bool, CancellationToken, Task<bool>> CanCreate =
        EF.CompileAsyncQuery((AppDbContext d, Guid job, string owner, bool personal, CancellationToken ct) =>
            d.Users.Any(u => u.Id == owner && u.IsActive && (personal || u.Balance > 0) && !d.Tasks.Any(t => t.Id == job)));

    private static readonly Func<AppDbContext, Guid, Guid, string, DateTime, CancellationToken, Task<Scope?>> Producer =
        EF.CompileAsyncQuery((AppDbContext d, Guid taskId, Guid sub, string user, DateTime now, CancellationToken ct) =>
            d.ExecutionLeases.Where(DispatchQueries.SupportsGraph)
                .Where(l => l.SubtaskId == sub && l.Subtask.TaskId == taskId && l.Subtask.Task.User.IsActive &&
                l.ProviderUserId == user && l.ReleasedAtUtc == null && l.ExpiresAtUtc > now &&
                (l.Subtask.Task.RegionExpiresAtUtc == null || l.Subtask.Task.RegionExpiresAtUtc > now) &&
                l.Subtask.AssignedProviderId == user && l.Subtask.DeviceId == l.DeviceId && l.Device.IsConnected &&
                l.Device.ProviderUserId == user && l.Device.Provider.IsActive &&
                (l.Subtask.Status == SubtaskStatus.Executing || l.Subtask.Status == SubtaskStatus.Assigned))
                .Select(l => new Scope(l.Subtask.Task.UserId, l.Id, l.Subtask.ActivationOfferJson, null)).SingleOrDefault());

    private static readonly Func<AppDbContext, Guid, Guid, string, string, string, bool, string?, DateTime, CancellationToken, Task<Scope?>> Consumer =
        EF.CompileAsyncQuery((AppDbContext d, Guid job, Guid sub, string user, string uri, string quoted,
                bool stage, string? sourceModel, DateTime now, CancellationToken ct) =>
            d.Tasks.Where(t => t.Id == job && t.User.IsActive && (t.UserId == user ||
                (t.RegionExpiresAtUtc == null || t.RegionExpiresAtUtc > now) &&
                t.Subtasks.Any(s => s.AssignedProviderId == user &&
                    (s.Status == SubtaskStatus.Assigned || s.Status == SubtaskStatus.Executing) &&
                    d.ExecutionLeases.Where(DispatchQueries.SupportsGraph).Any(l => l.SubtaskId == s.Id &&
                        l.ReleasedAtUtc == null && l.ExpiresAtUtc > now &&
                        l.ProviderUserId == user && l.DeviceId == s.DeviceId && l.Device.IsConnected && l.Device.Provider.IsActive) &&
                    (EF.Functions.Collate(s.OnnxModelBlobUri!, Exact) == uri ||
                     EF.Functions.Collate(s.ExecutionSpecJson, Exact).Contains(quoted) ||
                     EF.Functions.Collate(s.Params, Exact).Contains(quoted)))))
             .Select(t => new Scope(t.UserId, null, null,
                sourceModel != null && t.RegionExpiresAtUtc != null
                    // Replacement attempts retain the original graph and logical input addresses.
                    // Resolve aliases through the current attempt and recheck the manifest below.
                    ? t.Subtasks.Where(s => (s.Id == sub || s.PriorAttempts > 0 && s.OnnxModelBlobUri == sourceModel) &&
                            s.ExecutionSpecJson.Contains("\"regionSources\":{") &&
                            s.ExecutionSpecJson.Contains("\"reuse\":{"))
                        .Select(s => d.RegionSessions.Any(r => r.LastTaskId == t.Id && r.UserId == t.UserId &&
                                r.ClosedAtUtc == null && r.ExpiresAtUtc > now && r.ExpiresAtUtc == t.RegionExpiresAtUtc) &&
                            !d.ReviewRequests.Any(r => r.UserId == t.UserId && r.Kind == ReviewKind.AccountDeletion &&
                                r.ApprovedAtUtc != null && r.ResolvedAtUtc == null)
                            ? s.ExecutionSpecJson : "").FirstOrDefault()
                    : null)
             {
                 // A released lease may also contain failed uploads. Bind the read to the
                 // accepted plan or top-level output, never to the mere presence of a blob.
                 Artifact = sourceModel != null ? null : d.ExecutionLeases
                     .Where(l => l.SubtaskId == sub && l.Subtask.TaskId == t.Id &&
                         l.Subtask.Status == SubtaskStatus.Completed && l.ReleasedAtUtc != null &&
                         l.Subtask.DeviceId == l.DeviceId && l.Subtask.AssignedProviderId == l.ProviderUserId &&
                         (!stage || t.ExecutionPlans.Any(p => p.Stages.Any(s =>
                             EF.Functions.Collate(s.ModelBlobUri, Exact) == uri))))
                     .OrderByDescending(l => l.AcquiredAtUtc).ThenByDescending(l => l.ReleasedAtUtc).ThenByDescending(l => l.Id)
                     .Select(l => new Published(l.Id, stage ? null : l.Subtask.ResultsJson)).FirstOrDefault()
             }).SingleOrDefault());

    private static bool PublishedOutput(string? report, string uri)
    {
        if (report == null) return false;
        try
        {
            using var json = JsonDocument.Parse(report);
            if (json.RootElement.ValueKind != JsonValueKind.Object ||
                !json.RootElement.TryGetProperty("outputs", out var outputs) || outputs.ValueKind != JsonValueKind.Array)
                return false;
            foreach (var output in outputs.EnumerateArray())
                if (output.ValueKind == JsonValueKind.Object && output.TryGetProperty("fileUrl", out var url) &&
                    url.ValueKind == JsonValueKind.String && url.ValueEquals(uri))
                    return true;
            return false;
        }
        catch (JsonException) { return false; }
    }

    // Template source blobs can outlive a run. Authorize the exact source again for this active
    // worker. A user-supplied string anywhere in an unrelated JSON field never grants this right.
    private static readonly Func<AppDbContext, Guid, string, string, string, DateTime, CancellationToken, Task<Scope?>> SourceConsumer =
        EF.CompileAsyncQuery((AppDbContext d, Guid sourceId, string user, string uri, string quoted,
                DateTime now, CancellationToken ct) =>
            d.ExecutionLeases.Where(DispatchQueries.SupportsGraph)
                .Where(l => l.ProviderUserId == user && l.ReleasedAtUtc == null && l.ExpiresAtUtc > now &&
                    (l.Subtask.Task.RegionExpiresAtUtc == null || l.Subtask.Task.RegionExpiresAtUtc > now) &&
                    l.Device.IsConnected && l.Device.Provider.IsActive && l.Subtask.AssignedProviderId == user &&
                    l.Subtask.DeviceId == l.DeviceId && l.Subtask.Task.User.IsActive &&
                    (l.Subtask.Status == SubtaskStatus.Assigned || l.Subtask.Status == SubtaskStatus.Executing) &&
                    (EF.Functions.Collate(l.Subtask.OnnxModelBlobUri!, Exact) == uri ||
                     EF.Functions.Collate(l.Subtask.Params, Exact).Contains(quoted) &&
                        (d.StudioTurns.Any(turn => turn.TaskId == l.Subtask.TaskId && turn.Artifacts.Contains(uri)) ||
                        d.TemplateUploads.Any(u => u.TaskId == l.Subtask.TaskId && u.TemplateId == sourceId &&
                            u.ApiKeyId == l.Subtask.Task.BillingKeyId && EF.Functions.Collate(u.Artifact, Exact) == uri))))
                .Select(l => new Scope(l.Subtask.Task.UserId, null, null, null)).FirstOrDefault());

    private static ArtifactAddress Validate(Guid task, Guid subtask, TaskUploadFileType type, string name, string extension)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 512 || string.IsNullOrWhiteSpace(extension) ||
            extension.Length > 16 || !ArtifactReference.TryParse(ArtifactReference.Create(task, subtask, type, name, extension), out var address))
            throw new ArgumentException("Invalid task artifact reference.");
        if (type == TaskUploadFileType.Model && name is not ("model" or "checkpoint" or "optimizer" or "eval") &&
            (name, extension) is not (("program", "onnx") or ("manifest", "json")))
            throw new ArgumentException("Unknown model slot.");
        return address;
    }

    public async Task<TaskUploadUrlResult> GenerateUploadUrlAsync(string userId, Guid taskId, Guid subtaskId,
        TaskUploadFileType fileType, string inputName, string fileExtension, CancellationToken cancellationToken)
    {
        var key = Validate(taskId, subtaskId, fileType, inputName, fileExtension);
        Scope scope;
        if (TaskArtifactStorage.IsSource(fileType))
        {
            if (!await CanCreate(db, taskId, userId, run?.Personal == true, cancellationToken))
                throw new UnauthorizedAccessException();
            scope = new Scope(userId, null, null, null);
        }
        else
            scope = await Producer(db, taskId, subtaskId, userId, _clock.GetUtcNow().UtcDateTime, cancellationToken)
                ?? throw new UnauthorizedAccessException();
        if (scope.ActivationOfferJson is { } offered && !ActivationOffer.Read(offered).AllowsStorage(key))
            throw new UnauthorizedAccessException();
        var ticket = await storage.UploadAsync(key, scope.Owner, scope.Lease, cancellationToken);
        return new TaskUploadUrlResult(key.ToString(), ticket.Uri.AbsoluteUri, ticket.Expires);
    }

    public async Task<Uri> GenerateReadUrlAsync(string userId, Guid taskId, Guid subtaskId, TaskUploadFileType fileType,
        string inputName, string fileExtension, CancellationToken cancellationToken)
    {
        var key = Validate(taskId, subtaskId, fileType, inputName, fileExtension);
        string uri = key.ToString();
        bool stage = fileType == TaskUploadFileType.PlanStage;
        var sourceModel = TaskArtifactStorage.IsSource(fileType)
            ? ArtifactReference.Create(taskId, subtaskId, TaskUploadFileType.Model, "model", "onnx") : null;
        var scope = await Consumer(db, taskId, subtaskId, userId, uri, JsonSerializer.Serialize(uri),
            stage, sourceModel, _clock.GetUtcNow().UtcDateTime, cancellationToken);
        if (sourceModel == null)
        {
            if (scope?.Artifact is not { } artifact || !stage && !PublishedOutput(artifact.Report, uri))
                throw new UnauthorizedAccessException();
            return storage.Read(key, scope.Owner, artifact.Lease);
        }
        if (scope == null)
            scope = await SourceConsumer(db, taskId, userId, uri, JsonSerializer.Serialize(uri),
                _clock.GetUtcNow().UtcDateTime, cancellationToken);
        if (scope == null) throw new UnauthorizedAccessException();
        if (scope.RegionSpec != null)
        {
            var manifest = RegionSources.Parse(scope.RegionSpec) ?? throw new UnauthorizedAccessException();
            if (await manifest.ReadAsync(db, storage, key, scope.Owner, cancellationToken) is { } mapped) return mapped;
        }
        return storage.Read(key, scope.Owner, scope.Lease);
    }
}
