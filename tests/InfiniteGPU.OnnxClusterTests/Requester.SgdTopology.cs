using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.OnnxClusterTests;

internal sealed partial class Requester
{
    // Reconstruct round dependencies independently using the compact worker
    // contracts. No gradient, weight or signed URL is needed in the graph.
    private async Task VerifySgdTopologyAsync(Guid id, SubtaskDto[] jobs, int rounds, int batches,
        CancellationToken ct)
    {
        var trace = await ApiAsync<Topology>($"/api/tasks/{id:D}/topology", null, ct);
        var map = trace.Nodes.ToDictionary(row => row.SubtaskId);
        Check(map.Count == jobs.Length && map.Keys.ToHashSet().SetEquals(jobs.Select(job => job.Id)),
            "A training stage is missing in topology.");
        var stages = jobs.Where(job => job.ExecutionSpec?.Partition != null)
            .ToDictionary(job => job.ExecutionSpec!.Partition!.PartitionKey);
        Guid? prior = null;
        for (int step = 0; step < rounds; step++)
        {
            var compiler = jobs.Single(job => job.ExecutionSpec is { RunMode: "compile", TrainingRound: { } round } &&
                round.Index == step);
            Parents(compiler.Id, step, prior is Guid checkpoint ? [checkpoint] : []);
            var scoped = stages.Values.Where(job => job.TaskGraphPartitionId == compiler.Id).ToArray();
            var terminal = scoped.Single(job => job.ExecutionSpec!.Partition!.IsTerminal);
            var partials = scoped.Where(job => job.OutputArtifacts is [{ TensorName: SgdMicroBatchDto.Output }]).ToArray();
            Check(partials.Length == batches - 1, "Missing SGD contribution in task topology.");
            Check(partials.Select(job => job.ExecutionSpec!.Shard!.Index).Order()
                    .SequenceEqual(Enumerable.Range(0, batches - 1)) &&
                terminal.ExecutionSpec!.Shard!.Index == batches - 1, "The gradient contributions cover the wrong shards.");
            foreach (var job in scoped)
            {
                var keys = job.ExecutionSpec!.Partition!.InputPartitionKeys;
                IEnumerable<Guid> expected = keys.Count == 0 ? [compiler.Id] : keys.Select(key => stages[key].Id);
                if (job.Id == terminal.Id) expected = expected.Concat(partials.Select(p => p.Id));
                Parents(job.Id, step, expected);
            }
            prior = terminal.Id;
        }
        int samples = stages.Values.First(job => job.ExecutionSpec!.Partition!.IsTerminal)
            .OutputArtifacts.Single().Training!.SampleCount;
        var sizes = Enumerable.Range(0, batches)
            .Select(rank => TrainingShardPlanner.ComputeRange(samples, rank, batches).Count);
        Console.WriteLine($"Verified SGD partition, batches={batches}, samples={samples}, rows={string.Join("/", sizes)}.");

        void Parents(Guid job, int step, IEnumerable<Guid> ids)
        {
            var node = map[job];
            Check(node.Round == step && node.Predecessors.Order().SequenceEqual(ids.Order()) &&
                node.Predecessors.All(p => map[p].Level < node.Level),
                "A training dependency was attached to the wrong round or provider.");
        }
    }
}
