using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Data.Entities;
using Microsoft.EntityFrameworkCore;
using State = InfiniteGPU.Contracts.Models.TaskStatus;
using Task = System.Threading.Tasks.Task;

namespace InfiniteGPU.Backend.Features.Artifacts.Infrastructure;

/// <summary>
/// After a reviewed account closure the source/output namespace belongs solely to the requester.
/// Never follow artifact references from provider history or remove tasks, leases and receipts.
/// </summary>
internal sealed class RequesterCleanup(AppDbContext db, TaskArtifactStorage storage, TimeProvider time)
{
    internal const int BatchSize = 64;
    // Use the largest permitted SAS lifetime, even if the configured TTL was just reduced.
    // Wait after observing quiescence rather than trusting a supplied approval timestamp.
    private static readonly TimeSpan Drain = TimeSpan.FromMinutes(1445);
    private sealed record Work(Guid Id, string Owner, DateTime Approved, DateTime? Started, DateTime? Next);

    private static readonly Func<AppDbContext, DateTime, CancellationToken, Task<Work?>> Next =
        EF.CompileAsyncQuery((AppDbContext context, DateTime now, CancellationToken ct) =>
            context.ReviewRequests.TagWith("Cleanup.Next")
                .Where(r => r.Kind == ReviewKind.AccountDeletion && r.TaskId == null &&
                    r.ApprovedAtUtc >= r.RequestedAtUtc && r.ApprovedAtUtc <= now && r.ResolvedAtUtc == null &&
                    (r.NextAttemptUtc == null || r.NextAttemptUtc <= now))
                .OrderBy(r => r.NextAttemptUtc).ThenBy(r => r.Id)
                .Select(r => new Work(r.Id, r.UserId, r.ApprovedAtUtc!.Value, r.DrainStartedAtUtc, r.NextAttemptUtc)).FirstOrDefault());

    private static readonly Func<AppDbContext, Guid, string, DateTime, DateTime?, DateTime, DateTime, CancellationToken, Task<bool>> Ready =
        EF.CompileAsyncQuery((AppDbContext context, Guid id, string owner, DateTime approved,
            DateTime? started, DateTime lease, DateTime now, CancellationToken ct) =>
            context.Users.IgnoreQueryFilters().TagWith("Cleanup.Ready").Any(u => u.Id == owner && !u.IsActive &&
                context.ReviewRequests.Any(r => r.Id == id && r.UserId == owner && r.TaskId == null &&
                    r.Kind == ReviewKind.AccountDeletion && r.ResolvedAtUtc == null &&
                    r.ApprovedAtUtc == approved && r.DrainStartedAtUtc == started && r.NextAttemptUtc == lease) &&
                !context.Tasks.IgnoreQueryFilters().Any(t => t.UserId == owner &&
                    t.Status != State.Completed && t.Status != State.Failed) &&
                !context.ExecutionLeases.IgnoreQueryFilters().Any(l => l.Subtask.Task.UserId == owner &&
                    l.ReleasedAtUtc == null && l.ExpiresAtUtc > now) &&
                !context.RegionSessions.Any(s => s.UserId == owner && s.ClosedAtUtc == null && s.ExpiresAtUtc > now) &&
                !context.ReviewRequests.Any(r => r.UserId == owner &&
                    r.Kind == ReviewKind.StudioContent && r.ResolvedAtUtc == null)));

    internal async Task<bool> ProcessOneAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var job = await Next(db, now, ct);
        if (job == null) return false;
        // A crash leaves a bounded retry delay, never a permanent lock. Claim only
        // the exact queue row that was observed. No SQL transaction spans a blob call.
        var lease = now.AddMinutes(5);
        var pending = db.ReviewRequests.Where(r => r.Id == job.Id && r.UserId == job.Owner &&
            r.Kind == ReviewKind.AccountDeletion && r.TaskId == null && r.ApprovedAtUtc == job.Approved &&
            r.DrainStartedAtUtc == job.Started && r.ResolvedAtUtc == null);
        int claimed = await pending.Where(r => r.NextAttemptUtc == job.Next)
            .ExecuteUpdateAsync(set => set.SetProperty(r => r.NextAttemptUtc, lease), ct);
        if (claimed == 0) return true;
        var owned = pending.Where(r => r.NextAttemptUtc == lease);
        async Task DeferAsync()
        {
            var next = time.GetUtcNow().UtcDateTime.AddMinutes(10);
            await owned.ExecuteUpdateAsync(set => set.SetProperty(r => r.DrainStartedAtUtc, (DateTime?)null)
                .SetProperty(r => r.NextAttemptUtc, next), ct);
        }

        if (!await Ready(db, job.Id, job.Owner, job.Approved, job.Started, lease, now, ct))
        {
            await DeferAsync();
            return true;
        }
        // Renewed approval cannot reuse the previous approval's SAS drain.
        var started = job.Started is { } start && start >= job.Approved ? start : now;
        if (now < started + Drain)
        {
            await owned.ExecuteUpdateAsync(set => set.SetProperty(r => r.DrainStartedAtUtc, started)
                .SetProperty(r => r.NextAttemptUtc, started + Drain), ct);
            return true;
        }
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromMinutes(3));
        // A hold or account reactivation can occur during the inventory request or
        // between two deletes. Do not reuse a previous blob's authorization.
        async Task<bool> AuthorizedAsync(CancellationToken token)
        {
            var observed = time.GetUtcNow().UtcDateTime;
            if (observed >= lease || observed < started + Drain) return false;
            if (!await Ready(db, job.Id, job.Owner, job.Approved, job.Started, lease, observed, token)) return false;
            var checkedAt = time.GetUtcNow().UtcDateTime;
            return checkedAt >= started + Drain && checkedAt < lease;
        }

        int? deleted = await storage.ClearRequesterBatchAsync(job.Owner, BatchSize, AuthorizedAsync, limit.Token);
        var finished = time.GetUtcNow().UtcDateTime;
        if (deleted == null || finished >= lease)
            await DeferAsync();
        else if (deleted > 0)
            await owned.ExecuteUpdateAsync(set => set.SetProperty(r => r.NextAttemptUtc, finished), ct);
        else
        {
            // Never mark an empty account complete if it was reopened or a moderation
            // hold was added between the inventory check and this conditional update.
            int resolved = await owned.Where(r => db.Users.Any(u => u.Id == r.UserId && !u.IsActive) &&
                    !db.ReviewRequests.Any(h => h.UserId == r.UserId && h.Kind == ReviewKind.StudioContent &&
                        h.ResolvedAtUtc == null))
                .ExecuteUpdateAsync(set => set.SetProperty(r => r.ResolvedAtUtc, finished)
                    .SetProperty(r => r.NextAttemptUtc, (DateTime?)null), ct);
            if (resolved == 0) await DeferAsync();
        }
        return true;
    }
}

internal sealed partial class RequesterCleanupWorker(IServiceScopeFactory services,
    TimeProvider time, ILogger<RequesterCleanupWorker> logger) : BackgroundService
{
    [LoggerMessage(7251, LogLevel.Warning, "Requester cleanup deferred ({FailureType})")]
    private static partial void Deferred(ILogger logger, string failureType);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var delay = TimeSpan.FromMinutes(1);
        while (!stoppingToken.IsCancellationRequested)
        {
            await Task.Delay(delay, time, stoppingToken);
            delay = TimeSpan.FromMinutes(1);
            try
            {
                await using var scope = services.CreateAsyncScope();
                if (await scope.ServiceProvider.GetRequiredService<RequesterCleanup>().ProcessOneAsync(stoppingToken))
                    delay = TimeSpan.FromSeconds(2);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { Deferred(logger, ex.GetType().Name); }
        }
    }
}
