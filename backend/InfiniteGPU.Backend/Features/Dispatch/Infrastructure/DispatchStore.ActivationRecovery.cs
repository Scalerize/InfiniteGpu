using System.Text.Json;
using InfiniteGPU.Backend.Data;
using Microsoft.EntityFrameworkCore;
using Subtask = InfiniteGPU.Backend.Data.Entities.Subtask;

namespace InfiniteGPU.Backend.Features.Dispatch.Infrastructure;

public sealed partial class DispatchStore
{
    // Each direct input carries the first non-durable producer in its chain. A single bounded
    // read recovers all such starting points in a sweep, regardless of the number of layers.
    private static readonly Func<AppDbContext, Guid[], IAsyncEnumerable<Subtask>> ActivationRoots =
        EF.CompileAsyncQuery((AppDbContext context, Guid[] ids) =>
            context.Subtasks.TagWith("Dispatch.ActivationRoots").AsNoTracking()
                .Where(s => ids.Contains(s.Id) && s.Pipeline && s.DirectActivationId == null &&
                    s.PendingActivationId == null && s.ExecutionStageId != null && s.BatchGroupId != null &&
                    s.ReceiptJson == null && (s.Status == SubtaskStatus.Completed || s.ActivationOfferJson != null))
                .Select(s => new Subtask
                {
                    Id = s.Id, TaskId = s.TaskId, Pipeline = true, BatchGroupId = s.BatchGroupId,
                    ExecutionStageId = s.ExecutionStageId, ShardIndex = s.ShardIndex, ShardCount = s.ShardCount,
                    RequiredRamBytes = s.RequiredRamBytes, RequiredDiskBytes = s.RequiredDiskBytes,
                    ResourceSafetyFactor = s.ResourceSafetyFactor, PriorAttempts = s.PriorAttempts,
                    Params = s.Params, ExecutionSpecJson = s.ExecutionSpecJson, OnnxModelBlobUri = s.OnnxModelBlobUri
                }));

    private sealed record Restart(Guid Root, Guid NextId, Guid Plan, bool Split, int Item, int FirstWindow, int EndWindow);

    private async Task RestoreDirectInputsAsync(NextJob[] attempts, DateTime now, CancellationToken ct)
    {
        var roots = attempts.Where(a => a.Job.DirectActivationId != null)
            .Select(a => a.Job.DirectActivationId!.Value).Distinct().ToArray();
        var sources = await ActivationRoots(db, roots).ToArrayAsync(ct);
        Expect(sources.Length, roots.Length);

        // A split must be regenerated as a unit: mixing windows from two different executions
        // would not preserve their count, order or values. Other items keep their accepted work.
        var byRoot = new Dictionary<Guid, Subtask>();
        var splits = new Dictionary<(Guid Plan, int Item), Subtask>();
        var ranges = new List<Restart>();
        foreach (var source in sources.OrderBy(s => s.ExecutionStageId))
        {
            var part = Partition(source);
            var original = source.Id;
            var plan = source.BatchGroupId!.Value;
            bool split = part is { Index: 0, MaxWindows: > 1 };
            int item = part.Window?.Item ?? source.ShardIndex;
            source.Id = Guid.NewGuid();
            source.PriorAttempts++;
            byRoot.Add(original, source);
            if (split) splits.Add((plan, item), source);
            ranges.Add(new(original, source.Id, plan, split, item,
                split ? checked(item * part.MaxWindows) : 0, split ? checked((item + 1) * part.MaxWindows) : 0));
        }

        // If a split and one of its branches were both lost in this sweep, restart it just once.
        ranges.RemoveAll(r => !r.Split && splits.ContainsKey((r.Plan, r.Item)));
        for (int i = 0; i < attempts.Length; i++)
        {
            var (oldId, job) = attempts[i];
            if (!job.Pipeline || job.BatchGroupId is not Guid plan) continue;
            var root = job.DirectActivationId is Guid id ? byRoot[id] : null;
            if (splits.Count > 0 && JsonSerializer.Deserialize<PipelineParameters>(job.Params, Json)?.Partition is { } part &&
                splits.TryGetValue((plan, part.Window?.Item ?? job.ShardIndex), out var split))
                root = split;
            if (root == null) continue;
            if (root.TaskId != job.TaskId || root.BatchGroupId != plan) throw new ReservationConflictException();
            root.PriorAttempts = Math.Max(root.PriorAttempts, job.PriorAttempts);
            attempts[i] = new(oldId, root);
        }

        var payload = JsonSerializer.Serialize(ranges);
        var restarts = db.Database.SqlQuery<Restart>($"""
            SELECT [Root], [NextId], [Plan], [Split], [Item], [FirstWindow], [EndWindow] FROM OPENJSON({payload})
            WITH ([Root] uniqueidentifier, [NextId] uniqueidentifier, [Plan] uniqueidentifier,
                  [Split] bit, [Item] int, [FirstWindow] int, [EndWindow] int)
            """);
        var failed = attempts.Select(a => a.OldId).ToArray();
        var obsolete = from job in db.Subtasks.IgnoreQueryFilters()
                       join r in restarts on job.BatchGroupId equals r.Plan
                       where job.Pipeline && job.ReceiptJson == null &&
                           (job.ReplacedById == null || failed.Contains(job.Id)) &&
                           (job.Id == r.Root || job.DirectActivationId == r.Root ||
                            r.Split && job.ExecutionStage!.Index > 0 &&
                                (job.ExecutionStage.IsTerminal ? job.ShardIndex == r.Item :
                                    job.ShardIndex >= r.FirstWindow && job.ShardIndex < r.EndWindow))
                       select new { Job = job, r.NextId };
        var changed = await obsolete.ExecuteUpdateAsync(setters => setters
            .SetProperty(x => x.Job.Status, SubtaskStatus.Failed)
            .SetProperty(x => x.Job.ReplacedById, x => x.NextId)
            .SetProperty(x => x.Job.ActivationOfferJson, (string?)null)
            .SetProperty(x => x.Job.PendingActivationId, (Guid?)null)
            .SetProperty(x => x.Job.NextHeartbeatDueAtUtc, (DateTime?)null)
            .SetProperty(x => x.Job.FailedAtUtc, now)
            .SetProperty(x => x.Job.RequiresReassignment, false)
            .SetProperty(x => x.Job.FailureReason, "Rebuilding a lost direct input")
            .SetProperty(x => x.Job.ExecutionStateJson, """{"phase":"replaced"}"""), ct);
        if (changed < ranges.Count * 2) throw new ReservationConflictException();

        var next = ranges.Select(r => r.NextId).ToArray();
        var retired = db.Subtasks.IgnoreQueryFilters().Where(s => s.ReplacedById != null &&
            next.Contains(s.ReplacedById.Value)).Select(s => s.Id);
        await db.ExecutionLeases.IgnoreQueryFilters().Where(l => l.ReleasedAtUtc == null && retired.Contains(l.SubtaskId))
            .ExecuteUpdateAsync(setters => setters.SetProperty(l => l.ReleasedAtUtc, now), ct);
        await db.TaskItems.Where(i => i.ResultSubtaskId != null && retired.Contains(i.ResultSubtaskId.Value))
            .ExecuteUpdateAsync(setters => setters.SetProperty(i => i.ResultSubtaskId, (Guid?)null), ct);

        static PipelinePartition Partition(Subtask job) =>
            JsonSerializer.Deserialize<PipelineParameters>(job.Params, Json)?.Partition
            ?? throw new InvalidDataException("Missing pipeline stage for activation recovery.");
    }
}
