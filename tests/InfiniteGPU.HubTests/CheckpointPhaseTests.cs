using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed class CheckpointPhaseTests
{
    private static DecoderConfig Config => new()
    {
        ModelType = "llama", NumHiddenLayers = 30, HiddenSize = 64, IntermediateSize = 192,
        NumAttentionHeads = 4, NumKeyValueHeads = 2, MaxPositionEmbeddings = 2048,
        VocabSize = 9600, TorchDtype = "bfloat16", TieWordEmbeddings = true
    };

    [Theory]
    [InlineData(false, 4)]
    [InlineData(true, 6)]
    public void ReplayedLayersFitWithoutCrossingFilesOrAddingGroups(bool sliced, int groups)
    {
        var config = Config;
        var shape = config.Shape;
        var layers = new LayerRange(0, shape.Layers);
        var job = new Workload(64, 16, AdapterRank: 2, ReturnToEmbedding: true, SourceWeightBytes: 2)
            { PhaseWeights = true, StreamWeights = true, CheckpointActivations = true, SliceWeightRows = sliced };
        Assert.Equal(1, PipelinePlanner.CheckpointLayers(shape, job, layers));
        var capacity = sliced
            ? WeightPhasePlan.Measure(shape, job, layers).Fixed + 835584
            : PipelinePlanner.DiskBytes(shape, job, layers);
        var replay = new WeightPhasePlan(new(config, job, layers), capacity);
        var ordinary = new WeightPhasePlan(new(config, job with { CheckpointActivations = false }, layers), capacity);
        Assert.Equal(groups, ordinary.Count);
        Assert.Equal(sliced, ordinary.Intervals.Length != 0);
        Assert.Equal(ordinary.Count, replay.Count);
        Assert.Equal(ordinary.FixedBytes, replay.FixedBytes);
        Assert.True(replay.LargestBytes <= ordinary.LargestBytes);
        Assert.Contains(Enumerable.Range(0, shape.Layers), i => Parts(ordinary, i).Count() > 1);
        for (int i = 0; i < shape.Layers; i++) Assert.Single(Parts(replay, i));

        IEnumerable<int> Parts(WeightPhasePlan plan, int layer) =>
            WeightLayout.ForStage(shape, new(layer, 1), true)
                .Where(t => t.Name != WeightLayout.Embedding && t.Dimensions.Length == 2)
                .Select(t => plan.Part(t.Name)).Distinct();
    }

    [Fact]
    public void ARowIntervalCannotSplitAGroupAcrossSeparateDownloads()
    {
        var config = Config with { NumHiddenLayers = 3 };
        var shape = config.Shape;
        var layers = new LayerRange(0, shape.Layers);
        var job = new Workload(64, 16, ReturnToEmbedding: true, SourceWeightBytes: 2)
            { PhaseWeights = true, StreamWeights = true, SliceWeightRows = true };
        var cost = WeightPhasePlan.Measure(shape, job, layers);
        var plan = new WeightPhasePlan(new(config, job, layers), cost.Fixed + 20480);
        Assert.NotEmpty(plan.Intervals);
        var loaded = new HashSet<int>();
        int previous = WeightPhasePlan.Fixed;
        foreach (var tensor in WeightLayout.ForStage(shape, layers, true))
        {
            int group = plan.Part(tensor.Name);
            if (group == WeightPhasePlan.Fixed || previous == group) continue;
            Assert.True(loaded.Add(group));
            previous = group;
        }
    }
}
