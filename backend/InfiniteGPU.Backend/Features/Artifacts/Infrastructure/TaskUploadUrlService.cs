using System.Text.Json;
using InfiniteGPU.Backend.Data;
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
    private sealed record Scope(string Owner, Guid? Lease, string? ActivationOfferJson);
    private readonly TimeProvider _clock = time ?? TimeProvider.System;

    private static readonly Func<AppDbContext, Guid, string, bool, CancellationToken, Task<bool>> CanCreate =
        EF.CompileAsyncQuery((AppDbContext d, Guid job, string owner, bool personal, CancellationToken ct) =>
            d.Users.Any(u => u.Id == owner && u.IsActive && (personal || u.Balance > 0) && !d.Tasks.Any(t => t.Id == job)));

    private static readonly Func<AppDbContext, Guid, Guid, string, DateTime, CancellationToken, Task<Scope?>> Producer =
        EF.CompileAsyncQuery((AppDbContext d, Guid taskId, Guid sub, string user, DateTime now, CancellationToken ct) =>
            d.ExecutionLeases.Where(DispatchQueries.SupportsGraph)
                .Where(l => l.SubtaskId == sub && l.Subtask.TaskId == taskId &&
                l.ProviderUserId == user && l.ReleasedAtUtc == null && l.ExpiresAtUtc > now &&
                l.Subtask.AssignedProviderId == user && l.Subtask.DeviceId == l.DeviceId && l.Device.IsConnected &&
                l.Device.ProviderUserId == user && l.Device.Provider.IsActive &&
                (l.Subtask.Status == SubtaskStatus.Executing || l.Subtask.Status == SubtaskStatus.Assigned))
                .Select(l => new Scope(l.Subtask.Task.UserId, l.Id, l.Subtask.ActivationOfferJson)).SingleOrDefault());

    private static readonly Func<AppDbContext, Guid, Guid, string, string, string, bool, DateTime, CancellationToken, Task<Scope?>> Consumer =
        EF.CompileAsyncQuery((AppDbContext d, Guid job, Guid sub, string user, string uri, string quoted,
                bool activation, DateTime now, CancellationToken ct) =>
            d.Tasks.Where(t => t.Id == job && t.User.IsActive && (t.UserId == user ||
                t.Subtasks.Any(s => s.AssignedProviderId == user &&
                    (s.Status == SubtaskStatus.Assigned || s.Status == SubtaskStatus.Executing) &&
                    d.ExecutionLeases.Where(DispatchQueries.SupportsGraph).Any(l => l.SubtaskId == s.Id &&
                        l.ReleasedAtUtc == null && l.ExpiresAtUtc > now &&
                        l.ProviderUserId == user && l.DeviceId == s.DeviceId && l.Device.IsConnected && l.Device.Provider.IsActive) &&
                    (s.OnnxModelBlobUri == uri || s.ExecutionSpecJson.Contains(quoted) || s.Params.Contains(quoted)))))
             .Select(t => new Scope(t.UserId, d.ExecutionLeases
                .Where(l => l.SubtaskId == sub && l.Subtask.TaskId == t.Id && l.Subtask.Status == SubtaskStatus.Completed &&
                    (!activation || l.Subtask.ResultsJson != null && l.Subtask.ResultsJson.Contains(quoted)) &&
                    l.ReleasedAtUtc != null && l.Subtask.DeviceId == l.DeviceId && l.Subtask.AssignedProviderId == l.ProviderUserId)
                 .OrderByDescending(l => l.AcquiredAtUtc).ThenByDescending(l => l.ReleasedAtUtc).ThenByDescending(l => l.Id)
                .Select(l => (Guid?)l.Id).FirstOrDefault(), null)).SingleOrDefault());

    // Template source blobs can outlive a run. Authorize the exact source again for this active
    // worker. A user-supplied string anywhere in an unrelated JSON field never grants this right.
    private static readonly Func<AppDbContext, Guid, string, string, string, DateTime, CancellationToken, Task<Scope?>> SourceConsumer =
        EF.CompileAsyncQuery((AppDbContext d, Guid sourceId, string user, string uri, string quoted,
                DateTime now, CancellationToken ct) =>
            d.ExecutionLeases.Where(DispatchQueries.SupportsGraph)
                .Where(l => l.ProviderUserId == user && l.ReleasedAtUtc == null && l.ExpiresAtUtc > now &&
                    l.Device.IsConnected && l.Device.Provider.IsActive && l.Subtask.AssignedProviderId == user &&
                    l.Subtask.DeviceId == l.DeviceId && l.Subtask.Task.User.IsActive &&
                    (l.Subtask.Status == SubtaskStatus.Assigned || l.Subtask.Status == SubtaskStatus.Executing) &&
                    (l.Subtask.OnnxModelBlobUri == uri ||
                     l.Subtask.Params.Contains(quoted) &&
                        (d.StudioTurns.Any(turn => turn.TaskId == l.Subtask.TaskId && turn.Artifacts.Contains(uri)) ||
                        d.TemplateUploads.Any(u => u.TaskId == l.Subtask.TaskId && u.TemplateId == sourceId &&
                            u.ApiKeyId == l.Subtask.Task.BillingKeyId && u.Artifact == uri))))
                .Select(l => new Scope(l.Subtask.Task.UserId, null, null)).FirstOrDefault());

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
            scope = new Scope(userId, null, null);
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
        bool activation = key is { FileType: TaskUploadFileType.Output, FileExtension: "igpa" };
        var scope = await Consumer(db, taskId, subtaskId, userId, uri, JsonSerializer.Serialize(uri),
            activation, _clock.GetUtcNow().UtcDateTime, cancellationToken);
        if (activation && scope?.Lease == null) throw new UnauthorizedAccessException();
        if (scope == null && TaskArtifactStorage.IsSource(fileType))
            scope = await SourceConsumer(db, taskId, userId, uri, JsonSerializer.Serialize(uri),
                _clock.GetUtcNow().UtcDateTime, cancellationToken);
        if (scope == null) throw new UnauthorizedAccessException();
        return storage.Read(key, scope.Owner, scope.Lease);
    }
}
