using System.ComponentModel.DataAnnotations.Schema;
using System.Text.Json;
using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Features.Dispatch.Domain;
using InfiniteGPU.Backend.Features.Pricing.Domain;
using Microsoft.EntityFrameworkCore;
using TaskState = InfiniteGPU.Contracts.Models.TaskStatus;

namespace InfiniteGPU.Backend.Features.Dispatch.Infrastructure;

public sealed partial class DispatchStore
{
    private sealed record Entry(Guid JobId, string Provider, string Owner, string Rates, string Metrics);
    private sealed record Distribution(Guid JobId, string Receipt,
        [property: Column(TypeName = "decimal(28,12)")] decimal Credit);

    private static readonly Func<AppDbContext, Guid, IAsyncEnumerable<Entry>> AcceptedWork =
        EF.CompileAsyncQuery((AppDbContext d, Guid id) =>
            d.Subtasks.Where(s => s.TaskId == id && s.Task.PricingJson != null &&
                    s.Task.ChargedUsd == null && s.Status == SubtaskStatus.Completed)
                .OrderBy(s => s.Id)
                .Select(s => new Entry(s.Id, s.AssignedProviderId!, s.Task.UserId,
                    s.Task.PricingJson!, s.MeterJson!)));

    // Called with the parent row already locked. Publication of every credit, debit and receipt shares
    // the transaction that finalizes the last logical stage. A rejected intermediate result is free.
    private async Task SettleMeteredAsync(Guid taskId, DateTime now, CancellationToken ct)
    {
        var entries = await AcceptedWork(db, taskId).ToArrayAsync(ct);
        if (entries.Length == 0) return;
        var price = FrozenPrice.Restore(entries[0].Rates);
        var inputs = entries.Select(e => new Contribution(e.JobId,
            JsonSerializer.Deserialize<Meter>(e.Metrics) ?? throw new InvalidDataException("Missing work report."),
            e.Provider == e.Owner)).ToArray();
        var result = UsefulWork.Settle(price, inputs);
        var debit = result.Sum(p => p.Debit);
        Expect(await db.Tasks.Where(t => t.Id == taskId && t.ChargedUsd == null && t.PricingJson != null &&
                t.Status != TaskState.Failed && t.EstimatedCost >= debit)
            .ExecuteUpdateAsync(setters => setters.SetProperty(t => t.ChargedUsd, debit), ct));
        var changes = new Dictionary<string, decimal>(StringComparer.Ordinal);
        for (var i = 0; i < entries.Length; ++i)
        {
            var line = result[i];
            var row = entries[i];
            if (line.Debit == 0) continue;
            AddLedger(row.JobId, row.Provider, taskId, line.Credit, line.Debit, row.Owner, now);
            changes[row.Provider] = changes.GetValueOrDefault(row.Provider) + line.Credit;
            changes[row.Owner] = changes.GetValueOrDefault(row.Owner) - line.Debit;
        }
        var values = JsonSerializer.Serialize(result.Select(l =>
            new Distribution(l.SubtaskId, JsonSerializer.Serialize(l, Json), l.Credit)));
        var lines = db.Database.SqlQuery<Distribution>($"""
            SELECT [JobId], [Credit], [Receipt] FROM OPENJSON({values})
            WITH ([JobId] uniqueidentifier, [Credit] decimal(28,12), [Receipt] nvarchar(max))
            """);
        // SQL Server estimates 50 rows for OPENJSON even for a single stage. Provide a bounded
        // key predicate so small groups can seek their own rows instead of locking every completed
        // sibling task through IX_Subtasks_Status. The join still validates the entire distribution.
        IQueryable<Data.Entities.Subtask> accepted = db.Subtasks;
        if (result.Length <= 1024)
        {
            var ids = result.Select(l => l.SubtaskId).ToArray();
            accepted = accepted.Where(job => ids.Contains(job.Id));
        }
        var updates = from job in accepted
                      join line in lines on job.Id equals line.JobId
                      where job.TaskId == taskId && job.ReceiptJson == null && job.CostUsd == null &&
                            job.Status == SubtaskStatus.Completed && !job.Withdrawals.Any() && !job.Earnings.Any()
                      select new { Job = job, Line = line };
        Expect(await updates.ExecuteUpdateAsync(setters => setters
            .SetProperty(row => row.Job.CostUsd, row => row.Line.Credit)
            .SetProperty(row => row.Job.ReceiptJson, row => row.Line.Receipt), ct), result.Length);
        // Keep all task and stage writes ahead of shared account locks.
        if (changes.Count > 0) await UpdateBalancesAsync(changes, ct);
        await db.SaveChangesAsync(ct);
    }
}
