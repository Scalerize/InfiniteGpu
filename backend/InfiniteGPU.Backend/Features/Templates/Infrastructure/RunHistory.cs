using System.Linq.Expressions;
using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Features.Artifacts.Infrastructure;
using InfiniteGPU.Backend.Features.Language.Infrastructure;
using InfiniteGPU.Backend.Features.Tasks.Infrastructure;
using InfiniteGPU.Backend.Features.Templates.Application;
using InfiniteGPU.Backend.Shared.Services;
using Microsoft.EntityFrameworkCore;
using State = InfiniteGPU.Contracts.Models.TaskStatus;

namespace InfiniteGPU.Backend.Features.Templates.Infrastructure;

internal sealed class RunHistory(AppDbContext db, TaskArtifactStorage storage, TaskAssignmentService assignment,
    AdapterStorage adapters) : IRunHistory
{
    private static readonly Expression<Func<Data.Entities.Subtask, StoredOutput>> Accepted = s =>
        new StoredOutput(s.Id, s.ShardIndex, s.ResultsJson, s.ExecutionLeases.Where(l => l.ReleasedAtUtc != null &&
                l.DeviceId == s.DeviceId && l.ProviderUserId == s.AssignedProviderId)
            .OrderByDescending(l => l.AcquiredAtUtc).ThenByDescending(l => l.ReleasedAtUtc).ThenByDescending(l => l.Id)
            .Select(l => (Guid?)l.Id).FirstOrDefault(), s.Cooperative, s.ExecutionStageId != null);

    private static readonly Func<AppDbContext, string, Guid?, Guid, int, int, IAsyncEnumerable<StoredOutput>> ResultsPage =
        EF.CompileAsyncQuery((AppDbContext d, string user, Guid? key, Guid id, int offset, int take) =>
            d.Subtasks.TagWith("ProgrammaticAccess.ResultsPage").Where(s => s.TaskId == id && s.Task.UserId == user && s.Task.BillingKeyId == key &&
                    s.Task.User.IsActive && s.Task.Status == State.Completed && s.Status == SubtaskStatus.Completed &&
                    (s.Cooperative && s.ShardIndex == 0 && (offset == 0 || s.Task.Items.Any(i => i.Position == offset)) ||
                        !s.Cooperative && s.ShardIndex >= offset) &&
                    (s.ExecutionStageId == null && !s.Task.ExecutionPlans.Any() || s.ExecutionStage!.IsTerminal))
                .OrderBy(s => s.ShardIndex).ThenBy(s => s.ExecutionStage!.Index).ThenBy(s => s.Id)
                .Take(take).Select(Accepted));

    // Keep the checkpoint subqueries off the paged inference path. A second row
    // would indicate duplicate final assignments and must never be published.
    private static readonly Func<AppDbContext, string, Guid?, Guid, IAsyncEnumerable<StoredOutput>> TrainingResult =
        EF.CompileAsyncQuery((AppDbContext d, string user, Guid? key, Guid id) =>
            d.Subtasks.TagWith("ProgrammaticAccess.TrainingResult").Where(PublishedCheckpoints.FinalOrOther)
                .Where(s => s.TaskId == id && s.Task.UserId == user && s.Task.BillingKeyId == key &&
                    s.Task.User.IsActive && s.Task.Status == State.Completed && s.Status == SubtaskStatus.Completed && s.ReplacedById == null &&
                    s.Task.Type == TaskType.Train && !s.Cooperative)
                .OrderBy(s => s.Id).Take(2).Select(Accepted));

    private static readonly Func<AppDbContext, string, Guid?, Guid?, int, IAsyncEnumerable<StoredActivity>> Runs =
        EF.CompileAsyncQuery((AppDbContext d, string user, Guid? template, Guid? key, int offset) =>
            d.Tasks.TagWith("ProgrammaticAccess.Runs").Where(t => t.UserId == user && t.User.IsActive && t.BillingKeyId != null &&
                    (template == null || t.TemplateId == template) && (key == null || t.BillingKeyId == key))
                .OrderByDescending(t => t.CreatedAt).ThenByDescending(t => t.Id).Skip(offset).Take(51)
                .Select(t => new StoredActivity(t.Id, t.Name, t.TemplateId, t.TemplateVersion, t.BillingKeyId, t.Synthetic,
                    t.CreatedAt, t.Status, t.EstimatedCost, t.ChargedUsd, t.Items.Count())));

    public ValueTask<StoredActivity[]> ListAsync(string owner, Guid? templateId, Guid? keyId, int offset, CancellationToken ct) =>
        Runs(db, owner, templateId, keyId, offset).ToArrayAsync(ct);

    public async ValueTask<string[]> AdapterUrlsAsync(string owner, Guid? key, Guid id, CancellationToken ct)
    {
        // Use the export/resume checks for every accepted rank, even if only
        // the tensor leader owns a file. Never publish an incomplete adapter.
        var ranks = await LanguageStore.CheckpointsAsync(db, id, owner, key, true, ct);
        var source = adapters.Resolve(owner, id, ranks).Source;
        return source.Parts.Select(part => part.Url).ToArray();
    }

    public async ValueTask<StoredOutput[]> ReadAsync(string owner, Guid? key, RunTicket ticket, int offset, int take,
        CancellationToken ct)
    {
        if (!ticket.Training)
            return await ResultsPage(db, owner, key, ticket.TaskId, offset, take).ToArrayAsync(ct);
        if (offset > 0) return [];
        var rows = await TrainingResult(db, owner, key, ticket.TaskId).ToArrayAsync(ct);
        return rows.Length == 1 ? rows : throw new InvalidDataException("A single training result was expected.");
    }

    public Task<bool> CancelAsync(string owner, Guid id, CancellationToken ct) =>
        assignment.CancelTaskAsync(id, owner, ct);

    public string Download(ArtifactAddress address, string owner, Guid lease) =>
        storage.Read(address, owner, lease).AbsoluteUri;
}
