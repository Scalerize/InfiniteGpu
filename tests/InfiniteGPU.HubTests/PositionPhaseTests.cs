using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed class PositionPhaseTests
{
    private static readonly DecoderConfig Config = new()
    {
        ModelType = "gpt2", NumHiddenLayers = 6, HiddenSize = 128, IntermediateSize = 512,
        NumAttentionHeads = 4, MaxPositionEmbeddings = 65536, VocabSize = 4096, TieWordEmbeddings = true,
        AttentionBias = true, MlpBias = true, TorchDtype = "float16", Absolute = new("decoder.", "gelu_new")
    };

    private static readonly Workload Job = new(512, 96, Frames: 17, InferenceOnly: true, SourceWeightBytes: 2,
        ReturnToEmbedding: true) { StreamWeights = true, PhaseWeights = true, SliceWeightRows = true };

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void TheUnusedSuffixCannotAffectColdPlacement(int workers)
    {
        var shape = Config.Shape;
        var huge = shape with { Context = 1_000_000 };
        var devices = Enumerable.Range(0, workers).Select(i => new WorkerOffer($"pc{i}", 512L << 20,
            (1 + i) * 1e10, 4e6, .001, Cached: false, CacheLimitBytes: 512L << 10)).ToArray();
        var reference = PipelinePlanner.Plan(shape, Job, devices, workers);
        var actual = PipelinePlanner.Plan(huge, Job, devices, workers);
        Assert.Equal(reference.ProjectedSeconds, actual.ProjectedSeconds, precision: 9);
        Assert.Equal(reference.Stages.Select(s => (s.Worker, s.Layers, s.PeakBytes)),
            actual.Stages.Select(s => (s.Worker, s.Layers, s.PeakBytes)));
    }

    [Fact]
    public void PhysicalRowsStayValidatedAndLogicalRowsCoverExactlyTheLease()
    {
        var shape = Config.Shape;
        var layers = new LayerRange(0, shape.Layers);
        string name = shape.Absolute!.Positions;
        var cost = WeightPhasePlan.Measure(shape, Job, layers);
        long total = PipelinePlanner.StoredBytes(shape, Job, layers);
        var random = new Random(582);
        foreach (int context in new[] { 1, 31, 512, shape.Context - 1, shape.Context })
        {
            var job = Job with { ContextTokens = context, ChunkTokens = Math.Min(context, Job.ChunkTokens) };
            var stage = new StageDefinition(Config, job, layers);
            var limits = new HashSet<long> { cost.MinimumBytes, cost.MinimumBytes + 1, total, total - 1 };
            for (int i = 0; i < 12; i++) limits.Add(random.NextInt64(cost.MinimumBytes, total));
            foreach (long limit in limits)
            {
                var layout = new WeightPhasePlan(stage, limit);
                var estimate = WeightPhasePlan.Reload(shape, job, layers, limit);
                var table = layout.RowsFor(name);
                long omitted = 0;
                if (table != null)
                {
                    Assert.Equal(shape.Context, table.SourceRows);
                    Assert.Equal(context, table.Rows);
                    Assert.Equal(context, table.StartRow(table.End - 1) + table.HeightAt(table.End - 1));
                    Assert.Throws<ArgumentOutOfRangeException>(() => table.Part(context));
                    omitted = (shape.Context - context) * table.Stride;
                }
                Assert.Equal(omitted, estimate.OmittedBytes);
                Assert.Equal(layout.Intervals.Sum(s => s.Rows * s.Stride), estimate.FragmentBytes);
                Assert.Equal(total - layout.FixedBytes - omitted, estimate.Bytes);
                Assert.InRange(estimate.MinimumRequests, layout.Intervals.Sum(s => (long)s.Count), layout.Count);
            }
        }
    }
}
