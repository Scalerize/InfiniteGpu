using System.Text.Json;
using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Task = System.Threading.Tasks.Task;

namespace InfiniteGPU.Backend.Features.Dispatch.Infrastructure;

public sealed partial class DispatchStore
{
    private sealed record RankUpdate(int Shard, long Ram, long Disk, Guid? Preferred, string? CacheKey, string Spec);

    // The global grant lock is already held. Reuse all overlapping pending ranks in a single
    // guarded update, including the original leader with its private inputs and task-item links.
    // No accepted rate, cost ceiling, prior attempt or leased row may be overwritten here.
    private async Task ApplyPlacementAsync(WaitingJob row, Subtask[] members, CancellationToken ct)
    {
        int count = members.Length;
        int reused = Math.Min(row.Members, count);
        long memory = members.Sum(s => s.RequiredRamBytes), disk = members.Sum(s => s.RequiredDiskBytes);
        var now = Now;
        Expect(await db.Tasks.Where(t => t.Id == row.Id && t.Status == row.Status &&
                t.Subtasks.Count() == row.Members)
            .ExecuteUpdateAsync(setters => setters.SetProperty(t => t.UpdatedAt, now)
                .SetProperty(t => t.RequiredRamBytes, memory).SetProperty(t => t.RequiredDiskBytes, disk), ct));

        var pending = db.Subtasks.Where(s => s.TaskId == row.Id && s.BatchGroupId == row.Id &&
            s.Cooperative && s.ExecutionStageId == null && s.ShardCount == row.Members &&
            s.Status == SubtaskStatus.Pending && s.DeviceId == null && !s.ExecutionLeases.Any(l => l.ReleasedAtUtc == null) && (s.ShardIndex != 0 || s.Id == row.Leader));
        var ranks = RankTable(db, members, reused);
        var updates = from member in pending
                      join rank in ranks on member.ShardIndex equals rank.Shard
                      select new { Member = member, Rank = rank };
        Expect(await updates.ExecuteUpdateAsync(setters => setters
            .SetProperty(u => u.Member.ShardCount, count)
            .SetProperty(u => u.Member.RequiredRamBytes, u => u.Rank.Ram)
            .SetProperty(u => u.Member.RequiredDiskBytes, u => u.Rank.Disk)
            .SetProperty(u => u.Member.PreferredDeviceId, u => u.Rank.Preferred)
            .SetProperty(u => u.Member.OnnxModelBlobUri, u => u.Rank.CacheKey)
            .SetProperty(u => u.Member.ExecutionSpecJson, u => u.Rank.Spec), ct), reused);

        // Keep retired ranks and their released leases for audit without recording a failure.
        if (count < row.Members)
            Expect(await pending.Where(s => s.ShardIndex >= count).ExecuteUpdateAsync(setters => setters
                .SetProperty(s => s.ReplacedById, row.Leader)
                .SetProperty(s => s.RequiresReassignment, false)
                .SetProperty(s => s.ExecutionStateJson, """{"phase":"repartitioned"}"""), ct), row.Members - count);
        if (count <= reused) return;
        for (int i = reused; i < count; i++)
        {
            members[i].PriorAttempts = row.PriorAttempts;
            members[i].RequiresReassignment = row.PriorAttempts > 0;
            db.Subtasks.Add(members[i]);
        }
        await db.SaveChangesAsync(ct);
    }

    private static IQueryable<RankUpdate> RankTable(AppDbContext context, Subtask[] members, int reused)
    {
        var payload = JsonSerializer.Serialize(members.Take(reused).Select(s => new RankUpdate(s.ShardIndex,
            s.RequiredRamBytes, s.RequiredDiskBytes, s.PreferredDeviceId, s.OnnxModelBlobUri, s.ExecutionSpecJson)));
        return context.Database.SqlQuery<RankUpdate>($"""
            SELECT [Shard], [Ram], [Disk], [Preferred], [CacheKey], [Spec] FROM OPENJSON({payload})
            WITH ([Shard] int, [Ram] bigint, [Disk] bigint, [Preferred] uniqueidentifier,
                  [CacheKey] nvarchar(2048), [Spec] nvarchar(max))
            """);
    }

    // Text-to-audio starts with the decoder. Convert untouched example rows
    // into the initial cohort under the caller's grant and task locks.
    internal static async Task<bool> ConvertPredictorsAsync(AppDbContext context, Guid task, Guid leader,
        int previous, Subtask[] members, CancellationToken ct)
    {
        int count = members.Length, reused = Math.Min(previous, count);
        var pending = context.Subtasks.Where(s => s.TaskId == task && s.Pipeline && !s.Cooperative &&
            s.Status == SubtaskStatus.Pending && s.ShardCount == previous && s.DeviceId == null &&
            s.ExecutionStageId == null && (s.ShardIndex != 0 || s.Id == leader) && !s.ExecutionLeases.Any());
        var ranks = RankTable(context, members, reused);
        var updates = from member in pending
                      join rank in ranks on member.ShardIndex equals rank.Shard
                      select new { Member = member, Rank = rank };
        var stage = members[0].ExecutionStageId;
        var prompts = members[0].Params;
        var empty = count > 1 ? members[1].Params : "{}";
        int changed = await updates.ExecuteUpdateAsync(setters => setters
            .SetProperty(u => u.Member.Cooperative, true)
            .SetProperty(u => u.Member.Pipeline, false)
            .SetProperty(u => u.Member.BatchGroupId, task)
            .SetProperty(u => u.Member.ExecutionStageId, stage)
            .SetProperty(u => u.Member.ShardCount, count)
            .SetProperty(u => u.Member.RequiredRamBytes, u => u.Rank.Ram)
            .SetProperty(u => u.Member.RequiredDiskBytes, u => u.Rank.Disk)
            .SetProperty(u => u.Member.PreferredDeviceId, u => u.Rank.Preferred)
            .SetProperty(u => u.Member.OnnxModelBlobUri, u => u.Rank.CacheKey)
            .SetProperty(u => u.Member.ExecutionSpecJson, u => u.Rank.Spec)
            .SetProperty(u => u.Member.Params, u => u.Rank.Shard == 0 ? prompts : empty), ct);
        if (changed != reused) return false;
        if (previous > count)
            return await pending.Where(s => s.ShardIndex >= count).ExecuteUpdateAsync(setters => setters
                .SetProperty(s => s.ReplacedById, leader)
                .SetProperty(s => s.ExecutionStateJson, """{"phase":"repartitioned"}"""), ct) == previous - count;
        if (count > reused)
        {
            context.Subtasks.AddRange(members[reused..]);
            await context.SaveChangesAsync(ct);
        }
        return true;
    }
}
