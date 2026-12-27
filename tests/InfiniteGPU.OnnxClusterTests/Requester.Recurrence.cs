using InfiniteGPU.Backend.Data;
using InfiniteGPU.Contracts.Models;
using Microsoft.EntityFrameworkCore;
using Onnx;

namespace InfiniteGPU.OnnxClusterTests;

internal sealed partial class Requester
{
    // Count the physical objects without exposing a single private storage URI.
    private static readonly Func<AppDbContext, Guid, CancellationToken, Task<int>> StoredPrograms =
        EF.CompileAsyncQuery((AppDbContext db, Guid id, CancellationToken ct) =>
            db.ExecutionPlans.Where(p => p.TaskId == id)
                .SelectMany(p => p.Stages).Select(s => s.ModelBlobUri).Distinct().Count());

    private static async Task VerifyRecurrentProgramsAsync(AppDbContext db, Guid id, ModelCase fixture, Split split,
        SubtaskDto[] jobs, Lease[] leases, CancellationToken ct)
    {
        var plan = (await ReadPlans(db, id).ToArrayAsync(ct)).Single();
        var actual = plan.Stages.OrderBy(s => s.Index).ToArray();
        int programs = await StoredPrograms(db, id, ct);
        int groups = split == Split.Intervals2 ? 2 : 3;
        Check(actual.Length == groups + 1 && programs == 2, "Repeated intervals duplicated the immutable program.");
        var stages = await VerifyProgramsAsync(fixture, plan, actual.Length, null, jobs, ct, split);
        var seed = stages[0];
        var body = stages[1];
        Check(seed.ProgramIndex == null && body.ProgramIndex == null && stages.Skip(2).All(s =>
                s.ProgramIndex == 1 && s.OutputNames.SequenceEqual(body.OutputNames)) &&
            ModelProto.Parser.ParseFrom(body.ModelBytes).Graph.Node.Count(n => n.OpType == "Loop") == 1,
            "The state transition must reuse one physical loop.");
        var invariants = body.InputNames.Skip(body.OutputNames.Count).ToArray();
        bool fromSeed = invariants.Intersect(seed.OutputNames).Any();
        foreach (var next in stages.Skip(2))
        {
            int[] parents = fromSeed ? [0, next.Index - 1] : [next.Index - 1];
            Check(next.PredecessorIndices.SequenceEqual(parents) &&
                next.InputNames.SequenceEqual(body.OutputNames.Concat(invariants)),
                "The recurrent body lost its invariant or skipped a predecessor.");
        }
        if (fixture.Name is "recurrence" or "recurrence-migration")
            Check(fromSeed && invariants.Contains("shift") && stages.Take(2)
                    .SelectMany(s => ModelProto.Parser.ParseFrom(s.ModelBytes).Graph.Initializer)
                    .Count(t => t.Name == "matrix") == 1,
                "The rotating matrix must have exactly one physical owner.");
        var shards = jobs.Where(job => job.ExecutionSpec?.Partition != null)
            .ToDictionary(job => job.Id, job => job.ExecutionSpec!.Shard!.Index);
        var owners = leases.Where(l => l.ExecutionStageId.HasValue)
            .ToDictionary(l => (l.ExecutionStageId!.Value, shards[l.SubtaskId]), l => l.DeviceId);
        int seedMoves = 0, moves = 0;
        for (int batch = 0; batch < plan.MicroBatchCount; ++batch)
        {
            Guid Device(int index) => owners[(actual[index].Id, batch)];
            if (Device(0) != Device(1)) ++seedMoves;
            for (int index = 2; index < actual.Length; ++index)
                if (Device(index) != Device(index - 1)) ++moves;
            if (fixture.Name == "recurrence-migration")
                Check(Device(1) != Device(2), "The second interval did not change PC after the capacity drop.");
        }
        Console.WriteLine($"Verified state transfers, seedMoves={seedMoves}, intervalMoves={moves}.");
        long wire = actual.Sum(s => s.ModelSizeBytes);
        long physical = actual.Take(2).Sum(s => s.ModelSizeBytes);
        Console.WriteLine($"Verified intervals, groups={groups}, programs={programs}, batches={plan.MicroBatchCount}, " +
            $"logicalBytes={wire}, storedBytes={physical}, avoidedUploadBytes={wire - physical}, " +
            $"peak={actual.Max(s => s.EstimatedPeakMemoryBytes)}.");
    }
}
