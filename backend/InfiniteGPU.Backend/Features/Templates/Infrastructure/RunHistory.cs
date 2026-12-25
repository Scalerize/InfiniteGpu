using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Features.Artifacts.Infrastructure;
using InfiniteGPU.Backend.Features.Templates.Application;
using InfiniteGPU.Backend.Shared.Services;
using Microsoft.EntityFrameworkCore;
using State = InfiniteGPU.Contracts.Models.TaskStatus;

namespace InfiniteGPU.Backend.Features.Templates.Infrastructure;

internal sealed class RunHistory(AppDbContext db, TaskArtifactStorage storage, TaskAssignmentService assignment) : IRunHistory
{
    private static readonly Func<AppDbContext, string, Guid?, Guid, int, int, IAsyncEnumerable<StoredOutput>> ResultsPage =
        EF.CompileAsyncQuery((AppDbContext d, string user, Guid? key, Guid id, int offset, int take) =>
            d.Subtasks.TagWith("ProgrammaticAccess.ResultsPage").Where(s => s.TaskId == id && s.Task.UserId == user && s.Task.BillingKeyId == key &&
                    s.Task.Status == State.Completed && s.Status == SubtaskStatus.Completed &&
                    (s.Cooperative && s.ShardIndex == 0 && (offset == 0 || s.Task.Items.Any(i => i.Position == offset)) ||
                        !s.Cooperative && s.ShardIndex >= offset) &&
                    (s.ExecutionStageId == null && !s.Task.ExecutionPlans.Any() || s.ExecutionStage!.IsTerminal))
                .OrderBy(s => s.ShardIndex).ThenBy(s => s.ExecutionStage!.Index).ThenBy(s => s.Id)
                .Take(take)
                .Select(s => new StoredOutput(s.Id, s.ShardIndex, s.ResultsJson, s.ExecutionLeases.Where(l => l.ReleasedAtUtc != null &&
                        l.DeviceId == s.DeviceId && l.ProviderUserId == s.AssignedProviderId)
                    .OrderByDescending(l => l.AcquiredAtUtc).ThenByDescending(l => l.ReleasedAtUtc).ThenByDescending(l => l.Id)
                    .Select(l => (Guid?)l.Id).FirstOrDefault(), s.Cooperative)));

    private static readonly Func<AppDbContext, string, Guid?, Guid?, int, IAsyncEnumerable<StoredActivity>> Runs =
        EF.CompileAsyncQuery((AppDbContext d, string user, Guid? template, Guid? key, int offset) =>
            d.Tasks.TagWith("ProgrammaticAccess.Runs").Where(t => t.UserId == user && t.BillingKeyId != null &&
                    (template == null || t.TemplateId == template) && (key == null || t.BillingKeyId == key))
                .OrderByDescending(t => t.CreatedAt).ThenByDescending(t => t.Id).Skip(offset).Take(51)
                .Select(t => new StoredActivity(t.Id, t.Name, t.TemplateId, t.TemplateVersion, t.BillingKeyId, t.Synthetic,
                    t.CreatedAt, t.Status, t.EstimatedCost, t.ChargedUsd, t.Items.Count())));

    public ValueTask<StoredActivity[]> ListAsync(string owner, Guid? templateId, Guid? keyId, int offset, CancellationToken ct) =>
        Runs(db, owner, templateId, keyId, offset).ToArrayAsync(ct);

    public ValueTask<StoredOutput[]> ReadAsync(string owner, Guid? key, Guid id, int offset, int take, CancellationToken ct) =>
        ResultsPage(db, owner, key, id, offset, take).ToArrayAsync(ct);

    public Task<bool> CancelAsync(string owner, Guid id, CancellationToken ct) =>
        assignment.CancelTaskAsync(id, owner, ct);

    public string Download(ArtifactAddress address, string owner, Guid lease) =>
        storage.Read(address, owner, lease).AbsoluteUri;
}
