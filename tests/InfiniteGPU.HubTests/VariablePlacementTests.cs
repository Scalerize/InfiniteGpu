using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed class VariablePlacementTests
{
    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(true, 1024)]
    public void MixedLayersBalanceActualDownloadsWithinTheCacheBudget(bool limited, int steps)
    {
        var model = Sparse(2);
        var job = new Workload(64, 16, Frames: 3) { StreamWeights = true };
        const int count = 3;
        long bytes = PipelinePlanner.ModelBytes(model, 2);
        long disk = limited ? bytes * 12 / (10 * count) : long.MaxValue;
        var pcs = Enumerable.Range(0, count).Select(i =>
            new WorkerOffer($"pc{i}", 512L << 20, 32e9, 40e6, .001, false, CacheLimitBytes: disk)).ToArray();
        var options = new PlacementOptions(SearchSteps: steps);
        var plan = PipelinePlanner.Plan(model, job, pcs, count, options);
        // Nine dense layers at either end flank 18 much larger routed blocks.
        // Splitting the layer count equally would give the middle PC twelve routed blocks.
        double ideal = bytes * options.BandwidthWeight / pcs.Sum(w => w.LinkBytesPerSecond);
        Assert.InRange(plan.ProjectedSeconds, ideal, ideal * 1.15);
        Assert.Equal(bytes, plan.Stages.Sum(s => PipelinePlanner.StoredBytes(model, job, s.Layers)));
        Assert.All(plan.Stages, s => Assert.True(PipelinePlanner.DiskBytes(model, job, s.Layers) <= disk));
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(4, 0)]
    [InlineData(2, 65536)]
    public void WarmStagesChargeOnlySelectedExpertsAndExactLinks(int selected, int steps)
    {
        var model = Sparse(selected);
        var job = new Workload(16, 8, 3, Frames: 11) { StreamWeights = true };
        var options = new PlacementOptions(InferenceSequences: 3, SearchSteps: steps,
            ObservedLink: (a, b) => new(5 + Math.Abs(a[0] - b[0]), 600, 4));
        WorkerOffer[] pcs = [new("a", 512L << 20, 12e9, 25e6, .001), new("b", 512L << 20, 10e9, 80e6, .002),
            new("c", 512L << 20, 14e9, 40e6, .004)];
        var plan = PipelinePlanner.Plan(model, job, pcs, 3, options);
        long frames = options.Frames(job);
        var leader = pcs.Single(w => w.Id == plan.Stages[0].Worker);
        double total = 0, slowest = 0;
        foreach (var stage in plan.Stages)
        {
            var pc = pcs.Single(w => w.Id == stage.Worker);
            var range = stage.Layers;
            // Count per-expert slices on the logical tensors, independently of the storage prefix.
            long elements = WeightLayout.Enumerate(model, range, false)
                .Where(t => t.Name.StartsWith("model.layers.", StringComparison.Ordinal))
                .Sum(t => t.Name.Contains(".experts.") ? t.Elements / model.Experts!.Count * selected : t.Elements);
            if (range.End == model.Layers) elements += model.EmbeddingElements;
            double wire = pc == leader ? 0 : options.WireSeconds(leader, pc, model, job, range.End == model.Layers, frames);
            double execution = elements * job.WeightBytes / pc.ComputeBytesPerSecond + wire;
            Assert.Equal(execution, stage.ServiceSeconds, 10);
            total += execution;
            slowest = Math.Max(slowest, execution);
        }
        Assert.Equal(total + (frames - 1) * Math.Max(slowest, total / 3), plan.ProjectedSeconds, 10);
    }

    private static TransformerShape Sparse(int selected)
    {
        const int layers = 36;
        var model = new TransformerShape(layers, 512, 1024, 4, 2, 128, 8192, 4096, false, false, 1e6, 1e-6)
        {
            Experts = new(32, selected, 768, 0, new string('d', 9) + new string('e', 18) + new string('d', 9),
                ExpertPacking.FusedGateUp, true, "silu")
        };
        var encodings = WeightLayout.Enumerate(model, new(0, layers), false)
            .Select(t => (byte)(t.Dimensions.Length < 2 ? GgmlType.F32 :
                t.Name.Contains(".experts.") ? GgmlType.Q8_0 : GgmlType.Q4_K)).ToArray();
        return model with { Storage = new(encodings, false) };
    }
}
