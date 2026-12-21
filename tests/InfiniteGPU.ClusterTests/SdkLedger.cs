using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Data.Entities;
using InfiniteGPU.Contracts.Models;
using Microsoft.EntityFrameworkCore;
using Task = System.Threading.Tasks.Task;
using JobState = InfiniteGPU.Contracts.Models.TaskStatus;

namespace InfiniteGPU.ClusterTests;

internal static class SdkLedger
{
    private sealed record Settlement(bool Completed, int Stages, int Paid, bool Inconsistent);
    private static readonly Func<AppDbContext, string, IAsyncEnumerable<Settlement>> Jobs =
        EF.CompileAsyncQuery((AppDbContext db, string owner) => db.Tasks.AsNoTracking().Where(t => t.UserId == owner)
            .Select(t => new Settlement(t.Status == JobState.Completed && t.SubmissionSha256 != null,
                t.Subtasks.Count(), t.Subtasks.Count(s => s.CostUsd > 0),
                t.Subtasks.Any(s => s.Status != SubtaskStatus.Completed || s.CostUsd == null ||
                    s.ExecutionLeases.Count() != 1 || s.ExecutionLeases.Any(l => l.ReleasedAtUtc == null) ||
                    s.Earnings.Count() != (s.CostUsd > 0 ? 1 : 0) || s.Withdrawals.Count() != (s.CostUsd > 0 ? 1 : 0) ||
                    s.Earnings.Any(e => e.Status != EarningStatus.Paid || e.Amount != s.CostUsd) ||
                    s.Withdrawals.Any(w => w.Status != WithdrawalStatus.Settled || w.Amount != s.CostUsd * 1.2m)))));

    internal static async Task VerifyAsync(AppDbContext db, string owner, int expected, CancellationToken ct)
    {
        int jobs = 0, stages = 0, paid = 0;
        await foreach (var job in Jobs(db, owner).WithCancellation(ct))
        {
            if (!job.Completed || job.Stages != 3 || job.Inconsistent)
                throw new InvalidOperationException("Inconsistent SDK task or stage settlement.");
            jobs++;
            stages += job.Stages;
            paid += job.Paid;
        }
        if (jobs != expected) throw new InvalidOperationException("SDK call count differs from SQL jobs.");
        Console.WriteLine($"PASS SQL {jobs} tasks for {jobs} distinct requests plus one replay, " +
            $"{stages} released stages and {paid} billable stages settled exactly once.");
    }
}
