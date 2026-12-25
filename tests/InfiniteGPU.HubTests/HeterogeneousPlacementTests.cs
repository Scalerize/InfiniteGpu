using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed class HeterogeneousPlacementTests
{
    private const long MiB = 1 << 20;
    private static readonly TransformerShape Shape = new(9, 1024, 3072, 16, 8, 64, 4096, 4096,
        true, false, 1_000_000, 1e-6, QueryKeyNorm: true);
    private static readonly Workload Job = new Workload(128, 1, ReturnToEmbedding: true, SourceWeightBytes: 2)
        { StreamWeights = true };

    [Fact]
    public void OneStreamBalancesEqualLatencyCutsByTheSlowestWorker()
    {
        var peers = new WorkerOffer[] { new("a", 2L << 30, 1e9, 1e12, 0), new("b", 2L << 30, 1e9, 1e12, 0) };
        var shape = Shape with { Layers = 12 };
        var pair = PipelinePlanner.Plan(shape, Job, peers, 2);
        Assert.Equal([6, 6], pair.Stages.Select(s => s.Layers.Count));
        Assert.Single(PipelinePlanner.Plan(shape, Job, peers).Stages);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void QueuedModelBalancesActualLayerSizesIncludingRecurrentState(bool stream)
    {
        var shape = Shape with { Delta = new("ararraaar", 8, 24, 64, 4, 32) };
        var tensors = WeightLayout.Enumerate(shape, new(0, shape.Layers), false);
        shape = shape with { Storage = new(tensors.Select(_ => (byte)GgmlType.F32).ToArray(), false) };
        var job = Job with { StreamWeights = stream, ContextTokens = 4096 };
        for (int count = 2; count <= shape.Layers; count++)
        {
            var stages = PipelinePlanner.WaitingStages(shape, job, [], count, shape.Layers);
            Assert.Equal(count, stages.Length);
            Assert.Equal(shape.Layers, stages.Sum(s => s.Layers.Count));
            Assert.Equal(BestPeak(0, count), stages.Max(s => s.PeakBytes));
        }

        long BestPeak(int start, int left)
        {
            if (left == 1) return PipelinePlanner.EstimateBytes(shape, job, new(start, shape.Layers - start));
            long best = long.MaxValue;
            for (int end = start + 1; end <= shape.Layers - left + 1; end++)
            {
                long first = PipelinePlanner.EstimateBytes(shape, job, new(start, end - start));
                best = Math.Min(best, Math.Max(first, BestPeak(end, left - 1)));
            }
            return best;
        }
    }

    [Theory]
    [InlineData(65536)]
    [InlineData(256)]
    public void VariableLayersAndUnequalPcsFindTheSameFeasibleCohortsAsAnExhaustiveSearch(int steps)
    {
        int feasible = 0, rejected = 0, missed = 0;
        var random = new Random(9872);
        for (int scenario = 0; scenario < 800; scenario++)
        {
            int machines = random.Next(3, 7);
            int requested = random.Next(2, machines + 1);
            int first = random.Next(1, Shape.Layers - 1), second = random.Next(first, Shape.Layers);
            var codes = WeightLayout.ForStage(Shape, new(0, Shape.Layers), false)
                .Select(t => (byte)(t.Dimensions.Length == 1 || t.Name.Contains($".layers.{first}.") ? GgmlType.F32 :
                    t.Name.Contains($".layers.{second}.") ? GgmlType.Q8_0 : GgmlType.Q4_K)).ToArray();
            var shape = Shape with { Storage = new(codes, false) };
            var workers = Enumerable.Range(0, machines).Select(i =>
                new WorkerOffer($"pc-{i}", random.Next(207, 240) * MiB,
                    1e9 * random.Next(1, 50), 1e6 * random.Next(1, 1000), .001,
                    CacheLimitBytes: random.Next(15, 90) * MiB)).ToArray();
            var possible = Reachable(0, requested, 0);
            var plan = PipelinePlanner.Fit(shape, Job, workers, requested, new(SearchSteps: steps), false, default).Placement;
            if (plan == null)
            {
                if (possible) missed++;
                else rejected++;
                continue;
            }
            Assert.True(possible);
            feasible++;
            Assert.Equal(requested, plan.Stages.Count);
            Assert.Equal(requested, plan.Stages.DistinctBy(s => s.Worker).Count());
            int at = 0;
            foreach (var stage in plan.Stages)
            {
                var pc = workers.Single(w => w.Id == stage.Worker);
                var layers = stage.Layers;
                Assert.Equal(at, layers.Start);
                Assert.InRange(PipelinePlanner.DiskBytes(shape, Job, layers), 1, pc.CacheLimitBytes);
                Assert.Equal(PipelinePlanner.EstimateBytes(shape, Job, layers), stage.PeakBytes);
                Assert.InRange(stage.PeakBytes, 1, pc.MemoryBytes);
                at = layers.End;
            }
            Assert.Equal(shape.Layers, at);

            bool Reachable(int start, int left, int used)
            {
                for (int end = left == 1 ? shape.Layers : start + 1; end <= shape.Layers - left + 1; end++)
                {
                    LayerRange layers = new(start, end - start);
                    long disk = PipelinePlanner.DiskBytes(shape, Job, layers);
                    long memory = PipelinePlanner.EstimateBytes(shape, Job, layers);
                    for (int i = 0; i < workers.Length; i++)
                    {
                        if ((used & (1 << i)) != 0 || workers[i].CacheLimitBytes < disk ||
                            workers[i].MemoryBytes < memory) continue;
                        if (left == 1 || Reachable(end, left - 1, used | (1 << i))) return true;
                    }
                }
                return false;
            }
        }
        Assert.True(feasible > 0 && rejected > 0);
        Assert.Equal(0, missed);
    }
}
