using System.Globalization;
using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Data.Entities;
using InfiniteGPU.Backend.Features.Subtasks;
using InfiniteGPU.Backend.Features.Tasks.Application;
using InfiniteGPU.Backend.Features.Tasks.Models;
using InfiniteGPU.Backend.Shared.Hubs;
using InfiniteGPU.Contracts.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Job = InfiniteGPU.Backend.Data.Entities.Task;
using TaskState = InfiniteGPU.Contracts.Models.TaskStatus;

namespace InfiniteGPU.Backend.Features.Tasks.Infrastructure;

internal sealed class TaskReadStore(AppDbContext db, IMemoryCache cache, TimeProvider time) : ITaskHistory
{
    private sealed record Intake(int Pending, int Completed, int LastHour, decimal Paid);
    private sealed record Measurement(Intake Metrics, DateTime AtUtc);
    private static readonly TimeSpan SummaryLifetime = TimeSpan.FromSeconds(15);
    private static readonly SemaphoreSlim RefreshSummary = new(1, 1);
    private sealed record Work(Subtask Job, decimal Debit);

    // Sum posted debits independently of reservations and of the visible history page.
    private static readonly Func<AppDbContext, string, DateTime, CancellationToken, Task<RequestTotalsDto?>> Totals =
        EF.CompileAsyncQuery((AppDbContext d, string owner, DateTime since, CancellationToken ct) =>
            d.Users.Where(u => u.Id == owner && u.IsActive)
                .Select(u => new RequestTotalsDto(
                    d.Tasks.LongCount(t => t.UserId == u.Id && t.Status != TaskState.Completed &&
                        t.Status != TaskState.Failed && (!t.FillBindingsViaApi || t.Subtasks.Any())),
                    d.Tasks.LongCount(t => t.UserId == u.Id && t.CreatedAt >= since &&
                        (!t.FillBindingsViaApi || t.Subtasks.Any())),
                    d.Tasks.LongCount(t => t.UserId == u.Id && t.CreatedAt >= since && t.Status == TaskState.Completed &&
                        (!t.FillBindingsViaApi || t.Subtasks.Any())),
                    d.Withdrawals.Where(w => w.RequestorUserId == u.Id && w.Status == WithdrawalStatus.Settled)
                        .Sum(w => w.Amount)))
                .SingleOrDefault());

    public Task<RequestTotalsDto?> TotalsAsync(string owner, CancellationToken ct) =>
        Totals(db, owner, time.GetUtcNow().UtcDateTime.AddDays(-1), ct);

    // Keep LOBs and owned output collections off the history page. The debit ledger is authoritative.
    private static readonly Func<AppDbContext, string, TaskState?, int, int, IAsyncEnumerable<TaskDto>> Page =
        EF.CompileAsyncQuery((AppDbContext d, string owner, TaskState? status, int skip, int take) =>
            d.Tasks.AsNoTracking().Where(t => t.UserId == owner && t.User.IsActive &&
                    (!t.FillBindingsViaApi || t.Subtasks.Any()) && (!status.HasValue || t.Status == status))
                .OrderByDescending(t => t.CreatedAt).ThenByDescending(t => t.Id).Skip(skip).Take(take)
                .Select(t => new TaskDto
                {
                    Id = t.Id, Name = t.Name, Type = t.Type, ModelUrl = t.OnnxModelBlobUri ?? "",
                    Status = t.Status, FillBindingsViaApi = t.FillBindingsViaApi, CreatedAt = t.CreatedAt,
                    Personal = t.Personal, Mixed = t.Mixed, TemplateId = t.TemplateId, TemplateVersion = t.TemplateVersion, Synthetic = t.Synthetic,
                    StudioConversationId = t.TemplateId != null && t.BillingKeyId == null
                        ? d.StudioTurns.Where(turn => turn.TaskId == (t.ToolRootId ?? t.Id) && !turn.Conversation.Archived)
                            .Select(turn => (Guid?)turn.ConversationId).FirstOrDefault() : null,
                    ViaApi = t.BillingKeyId != null || t.FillBindingsViaApi,
                    CompletionPercent = t.CompletionPercent,
                    SubtasksCount = t.Subtasks.Count,
                    DurationSeconds = t.Subtasks.Sum(s => s.DurationSeconds) ?? 0,
                    EstimatedCost = t.PricingJson == null
                        ? t.Withdrawals.Where(w => w.Status == WithdrawalStatus.Settled).Sum(w => w.Amount)
                        : t.ChargedUsd ?? (t.Status == TaskState.Failed ? 0m : t.EstimatedCost),
                    Inference = t.FillBindingsViaApi ? new TaskDto.InferenceParametersDto
                    {
                        Bindings = t.InferenceBindings.Where(b => t.FillBindingsViaApi).OrderBy(b => b.TensorName)
                            .ThenBy(b => b.Id).Select(b => new TaskDto.InferenceParametersDto.BindingDto
                            { TensorName = b.TensorName, PayloadType = b.PayloadType }).ToList()
                    } : null
                }));

    internal static readonly Func<AppDbContext, string, Guid, Guid?, bool, CancellationToken, Task<TaskDto?>> Detail =
        EF.CompileAsyncQuery((AppDbContext d, string owner, Guid id, Guid? key, bool replay, CancellationToken token) =>
            d.Tasks.AsNoTracking().AsSplitQuery().Where(t => t.Id == id && t.UserId == owner && t.User.IsActive &&
                    (key == null || t.BillingKeyId == key))
                .Select(t => new TaskDto
                {
                    Id = t.Id, Name = t.Name, Type = t.Type, ModelUrl = t.OnnxModelBlobUri ?? "",
                    OptimizerModelUrl = t.OptimizerModelBlobUri, CheckpointUrl = t.CheckpointBlobUri,
                    EvalModelUrl = t.EvalModelBlobUri, FillBindingsViaApi = t.FillBindingsViaApi,
                    Status = t.Status, CreatedAt = t.CreatedAt, CompletionPercent = t.CompletionPercent,
                    Personal = t.Personal, Mixed = t.Mixed, TemplateId = t.TemplateId, TemplateVersion = t.TemplateVersion, Synthetic = t.Synthetic,
                    StudioConversationId = t.TemplateId != null && t.BillingKeyId == null
                        ? d.StudioTurns.Where(turn => turn.TaskId == (t.ToolRootId ?? t.Id) && !turn.Conversation.Archived)
                            .Select(turn => (Guid?)turn.ConversationId).FirstOrDefault() : null,
                    ViaApi = t.BillingKeyId != null || t.FillBindingsViaApi,
                    SubtasksCount = t.Subtasks.Count, DurationSeconds = t.Subtasks.Sum(s => s.DurationSeconds) ?? 0,
                    // A create retry returns the accepted ceiling even after settlement or cancellation.
                    // History instead shows the actual charge when the task is terminal.
                    EstimatedCost = replay ? t.EstimatedCost : t.PricingJson == null
                        ? t.Withdrawals.Where(w => w.Status == WithdrawalStatus.Settled).Sum(w => w.Amount)
                        : t.ChargedUsd ?? (t.Status == TaskState.Failed ? 0m : t.EstimatedCost),
                    Inference = t.Type == TaskType.Inference ? new TaskDto.InferenceParametersDto
                    {
                        Bindings = t.InferenceBindings.OrderBy(b => b.TensorName).ThenBy(b => b.Id)
                            .Select(b => new TaskDto.InferenceParametersDto.BindingDto
                            {
                                TensorName = b.TensorName, PayloadType = b.PayloadType,
                                FileUrl = b.FileUrl, Payload = b.Payload
                            }).ToList(),
                        Outputs = t.OutputBindings.OrderBy(b => b.TensorName).ThenBy(b => b.Id)
                            .Select(b => new TaskDto.InferenceParametersDto.OutputBindingDto
                            {
                                TensorName = b.TensorName, PayloadType = b.PayloadType, FileFormat = b.FileFormat
                            }).ToList()
                    } : null
                }).SingleOrDefault());

    private static readonly Func<AppDbContext, string, Guid, Guid?, int, int, IAsyncEnumerable<Work>> WorkPage =
        EF.CompileAsyncQuery((AppDbContext d, string owner, Guid id, Guid? work, int skip, int take) =>
            d.Subtasks.IgnoreQueryFilters().AsNoTracking().Where(s => s.TaskId == id && s.Task.UserId == owner && s.Task.User.IsActive &&
                // Keep all attempted ranks, including failed leases. A never-granted rank folded
                // into a new partition has no execution history to present on the task page.
                (work.HasValue ? s.Id == work : s.ReplacedById == null || s.Status != SubtaskStatus.Pending))
                .OrderByDescending(s => s.CreatedAt).ThenByDescending(s => s.Id).Skip(skip).Take(take)
                .Select(s => new Work(new Subtask
                {
                    Params = work.HasValue ? s.Params : "", Id = s.Id, TaskId = s.TaskId, Task = new Job { Id = s.TaskId, Type = s.Task.Type },
                    Status = s.Status, Progress = s.Progress, BatchGroupId = s.BatchGroupId, ShardIndex = s.ShardIndex,
                    ExecutionSpecJson = s.ExecutionSpecJson, ExecutionStateJson = s.ExecutionStateJson,
                    OnnxModelBlobUri = s.OnnxModelBlobUri, ResultsJson = s.ResultsJson, DurationSeconds = s.DurationSeconds,
                    CreatedAt = s.CreatedAt, AssignedAt = s.AssignedAt, StartedAt = s.StartedAt,
                    CompletedAt = s.CompletedAt, FailureReason = s.FailureReason, FailedAtUtc = s.FailedAtUtc,
                    LastHeartbeatAtUtc = s.LastHeartbeatAtUtc, NextHeartbeatDueAtUtc = s.NextHeartbeatDueAtUtc,
                    RequiresReassignment = s.RequiresReassignment, ReassignmentRequestedAtUtc = s.ReassignmentRequestedAtUtc,
                    RequiredRamBytes = s.RequiredRamBytes, RequiredVideoMemoryBytes = s.RequiredVideoMemoryBytes,
                    RequiredDiskBytes = s.RequiredDiskBytes, RequiredComputeTops = s.RequiredComputeTops,
                    RequiredNetworkMbps = s.RequiredNetworkMbps, RequiresGpu = s.RequiresGpu,
                    RequiresNpu = s.RequiresNpu, ResourceSafetyFactor = s.ResourceSafetyFactor
                }, s.Withdrawals.Where(w => w.Status == WithdrawalStatus.Settled).Sum(w => w.Amount))));

    private static readonly Func<AppDbContext, string, Guid, Guid, int, int, IAsyncEnumerable<SubtaskTimelineEvent>> Timeline =
        EF.CompileAsyncQuery((AppDbContext d, string owner, Guid id, Guid work, int skip, int take) =>
            d.SubtaskTimelineEvents.IgnoreQueryFilters().AsNoTracking().Where(e => e.SubtaskId == work && e.Subtask.TaskId == id &&
                e.Subtask.Task.UserId == owner && e.Subtask.Task.User.IsActive)
                .OrderByDescending(e => e.CreatedAtUtc).ThenByDescending(e => e.Id).Skip(skip).Take(take));

    // Independent UNION ALL branches prevent fan-out when a task has multiple jobs or credits.
    // Use the time a provider was actually credited, independently of when the work finished.
    private static readonly Func<AppDbContext, DateTime, DateTime, DateTime, CancellationToken, Task<Intake?>> Summary =
        EF.CompileAsyncQuery((AppDbContext d, DateTime day, DateTime hour, DateTime now, CancellationToken token) =>
            d.Subtasks.Where(s => (s.Status == SubtaskStatus.Pending || s.Status == SubtaskStatus.Failed && s.RequiresReassignment)
                    && s.Task.Status != TaskState.Completed && s.Task.Status != TaskState.Failed
                    && !s.Task.Personal && s.Task.User.IsActive && s.Task.User.Balance > 0
                    && s.RequiredRamBytes > 0 && s.RequiredDiskBytes >= 0 && s.RequiredVideoMemoryBytes >= 0
                    && s.ResourceSafetyFactor >= 0.50m && s.ResourceSafetyFactor <= 0.80m
                    && (!s.Cooperative || s.ShardCount > 0)
                    && !s.ExecutionLeases.Any(l => l.ReleasedAtUtc == null))
                .Select(s => new { Pending = 1, Completed = 0, LastHour = 0, Paid = 0m })
                .Concat(d.Subtasks.Where(s => s.Status == SubtaskStatus.Completed && !s.Task.Personal &&
                        (!s.Task.Mixed || s.AssignedProviderId != s.Task.UserId) && s.CompletedAt >= day && s.CompletedAt <= now)
                    .Select(s => new { Pending = 0, Completed = 1, LastHour = s.CompletedAt >= hour ? 1 : 0, Paid = 0m }))
                .Concat(d.Earnings.Where(e => e.Status == EarningStatus.Paid && e.PaidAtUtc >= day && e.PaidAtUtc <= now)
                    .Select(e => new { Pending = 0, Completed = 0, LastHour = 0, Paid = e.Amount }))
                .GroupBy(_ => 1).Select(g => new Intake(g.Sum(x => x.Pending), g.Sum(x => x.Completed),
                    g.Sum(x => x.LastHour), g.Sum(x => x.Paid))).SingleOrDefault());

    public Task<TaskDto[]> ListAsync(RequestHistory request, CancellationToken ct) =>
        Page(db, request.Owner, request.Status, request.Page.Skip, request.Page.Take).ToArrayAsync(ct).AsTask();

    public Task<TaskDto?> FindAsync(string owner, Guid id, CancellationToken ct) => Detail(db, owner, id, null, false, ct);

    public async Task<SubtaskDto[]> ListWorkAsync(WorkHistory request, CancellationToken ct)
    {
        var result = new List<SubtaskDto>(request.Page.Take);
        await foreach (var work in WorkPage(db, request.Owner, request.TaskId, null, request.Page.Skip, request.Page.Take)
            .WithCancellation(ct))
            result.Add(SubtaskMapping.CreateDto(work.Job, isRequestorView: true, compact: true, requesterDebit: work.Debit));
        return result.ToArray();
    }

    public async Task<SubtaskDto?> FindWorkAsync(WorkDetails request, CancellationToken ct)
    {
        var work = await WorkPage(db, request.Owner, request.TaskId, request.WorkId, 0, 1).SingleOrDefaultAsync(ct);
        if (work == null) return null;
        work.Job.TimelineEvents = await Timeline(db, request.Owner, request.TaskId, request.WorkId,
            request.Timeline.Skip, request.Timeline.Take).ToListAsync(ct);
        return SubtaskMapping.CreateDto(work.Job, isRequestorView: true, requesterDebit: work.Debit);
    }

    public async Task<RequestorIntakeDto> IntakeAsync(CancellationToken ct)
    {
        var sample = await MeasureAsync(ct);
        var metrics = sample.Metrics;
        var perHour = (int)Math.Round(metrics.Completed / 24.0);
        return new RequestorIntakeDto
        {
            ConnectedNodes = TaskHub.GetConnectedNodesCount(), TotalProvidedTasks = metrics.Completed,
            TasksPerHour = perHour, AvailableTasks = metrics.Pending, TaskThroughput = $"{perHour} tasks / hr",
            CompletionCountLastHour = metrics.LastHour, ProviderEarningsUsd24h = metrics.Paid,
            MeasuredAtUtc = sample.AtUtc,
            TotalEarnings = "$" + metrics.Paid.ToString("N1", CultureInfo.InvariantCulture)
        };
    }

    private async Task<Measurement> MeasureAsync(CancellationToken ct)
    {
        Measurement? Cached() => cache.TryGetValue<Measurement>(typeof(Measurement), out var value)
            && value != null && time.GetUtcNow().UtcDateTime - value.AtUtc < SummaryLifetime ? value : null;

        if (Cached() is { } current) return current;
        await RefreshSummary.WaitAsync(ct);
        try
        {
            if (Cached() is { } ready) return ready;
            var now = time.GetUtcNow().UtcDateTime;
            var metrics = await Summary(db, now.AddDays(-1), now.AddHours(-1), now, ct) ?? new Intake(0, 0, 0, 0m);
            return cache.Set(typeof(Measurement), new Measurement(metrics, now),
                new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = SummaryLifetime });
        }
        finally { RefreshSummary.Release(); }
    }
}
