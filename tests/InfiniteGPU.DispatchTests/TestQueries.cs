namespace InfiniteGPU.DispatchTests;

internal sealed record Snapshot(
    Guid TaskId, TaskState Parent, SubtaskStatus Status, Guid? Device, string? Provider,
    int Progress, bool Retry, DateTime? Due, string? Result, int Activities,
    int LiveLeases, int Leases, int Earnings, int Debits, decimal Credit, decimal Debit);

internal sealed record PlanLifecycle(ExecutionPlanStatus Status, bool HasDecoder, bool Finished);

internal static class TestQueries
{
    internal static readonly Func<AppDbContext, Guid, CancellationToken, Task<PlanLifecycle>> Plan =
        EF.CompileAsyncQuery((AppDbContext db, Guid id, CancellationToken ct) =>
            db.ExecutionPlans.AsNoTracking().Where(p => p.TaskId == id)
                .Select(p => new PlanLifecycle(p.Status, p.MediaDecoderJson != null, p.CompletedAtUtc.HasValue)).Single());

    internal static readonly Func<AppDbContext, Guid, CancellationToken, Task<Snapshot>> State =
        EF.CompileAsyncQuery((AppDbContext db, Guid id, CancellationToken ct) =>
            db.Subtasks.AsNoTracking().Where(s => s.Id == id)
                .Select(s => new Snapshot(s.TaskId, s.Task.Status, s.Status, s.DeviceId, s.AssignedProviderId,
                    s.Progress, s.RequiresReassignment, s.NextHeartbeatDueAtUtc, s.ResultsJson, s.TimelineEvents.Count(),
                    s.ExecutionLeases.Count(l => l.ReleasedAtUtc == null), s.ExecutionLeases.Count(),
                    s.Earnings.Count(), s.Withdrawals.Count(), s.Earnings.Sum(e => e.Amount), s.Withdrawals.Sum(w => w.Amount)))
                .Single());

    internal static readonly Func<AppDbContext, string, CancellationToken, Task<decimal>> Balance =
        EF.CompileAsyncQuery((AppDbContext db, string id, CancellationToken ct) =>
            db.Users.Where(u => u.Id == id).Select(u => u.Balance).Single());

    internal static readonly Func<AppDbContext, Guid, CancellationToken, Task<int>> Cached =
        EF.CompileAsyncQuery((AppDbContext db, Guid id, CancellationToken ct) =>
            db.DeviceModelCaches.Count(m => m.DeviceId == id));

    internal static readonly Func<AppDbContext, Guid, SubtaskStatus, CancellationToken, Task<int>> Count =
        EF.CompileAsyncQuery((AppDbContext db, Guid id, SubtaskStatus status, CancellationToken ct) =>
            db.Subtasks.Count(s => s.TaskId == id && s.Status == status));
}
