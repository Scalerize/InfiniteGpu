using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed class ExpertPhaseTests
{
    private static DecoderConfig Fixture(ExpertPacking packing, bool gguf)
    {
        var config = new DecoderConfig
        {
            ModelType = ExpertGeometry.Implementation, NumHiddenLayers = 6, HiddenSize = 256,
            IntermediateSize = 512, NumAttentionHeads = 4, NumKeyValueHeads = 2,
            MaxPositionEmbeddings = 2048, VocabSize = 1024, TorchDtype = "bfloat16",
            Experts = new(8, 1, 256, 256, "eedeee", packing, true, "silu",
                SparsePrefix: packing == ExpertPacking.Numbered, WeightSuffix: packing != ExpertPacking.FusedGateUp)
        };
        var all = new LayerRange(0, config.NumHiddenLayers);
        var codes = WeightLayout.Enumerate(config.Shape, all, false)
            .Select(t => (byte)(!gguf ? GgmlType.Bf16 :
                t.Dimensions.Length > 1 && t.Dimensions[^1] % 256 == 0 ? GgmlType.Q4_K : GgmlType.F32))
            .ToArray();
        config = config with { Storage = new(codes, gguf, gguf) };
        config.Validate();
        return config;
    }

    [Theory]
    [InlineData(ExpertPacking.Separate, false)]
    [InlineData(ExpertPacking.Numbered, true)]
    [InlineData(ExpertPacking.Stacked, false)]
    [InlineData(ExpertPacking.FusedGateUp, true)]
    public void KeepEachExpertBankInOnePhaseForEveryTopK(ExpertPacking packing, bool gguf)
    {
        var config = Fixture(packing, gguf);
        var job = new Workload(64, 16, SourceWeightBytes: 2) { PhaseWeights = true, StreamWeights = true };
        var all = new LayerRange(0, config.NumHiddenLayers);

        var random = new Random(1733);
        foreach (var layers in new[] { all, new(1, 4), new(1, 1), new(3, 3) })
        {
            var stage = new StageDefinition(config, job, layers);
            var shape = config.Shape;
            long total = PipelinePlanner.StoredBytes(shape, job, layers);
            long minimum = PipelinePlanner.DiskBytes(shape, job, layers);
            Assert.True(minimum < total);
            if (layers == all) Assert.True(minimum < total / 3);
            var alternate = config with { Experts = config.Experts! with { Selected = 4 } };
            var withoutRoute = stage with { Config = alternate };
            Assert.Equal(minimum, PipelinePlanner.DiskBytes(alternate.Shape, job, layers));
            Assert.Throws<IOException>(() => new WeightPhasePlan(stage, minimum - 1));
            var tensors = WeightLayout.ForStage(shape, layers, false).ToArray();
            var banks = tensors.Where(t => t.Name.Contains(".experts.", StringComparison.Ordinal))
                .GroupBy(t => t.Name[..t.Name.IndexOf(".experts.", StringComparison.Ordinal)]).ToArray();
            Assert.NotEmpty(banks);
            foreach (long limit in new[] { minimum, total - 1, total, random.NextInt64(minimum, total) })
            {
                var plan = new WeightPhasePlan(stage, limit);
                var other = new WeightPhasePlan(withoutRoute, limit);
                Assert.Equal(tensors.Select(t => plan.Part(t.Name)), tensors.Select(t => other.Part(t.Name)));
                foreach (var bank in banks)
                    Assert.Single(bank.Select(t => plan.Part(t.Name)).Distinct());
                long reload = plan.Groups.Sum(group => group.Sum(t => t.StorageBytes(config.SourceWeightBytes)));
                Assert.Equal(total, plan.FixedBytes + reload);
                Assert.Equal(reload, WeightPhasePlan.ReloadBytes(shape, job, layers, limit));
                Assert.True(plan.FixedBytes + plan.LargestBytes <= limit);
            }
        }
    }

    [Theory]
    [InlineData(ExpertPacking.Separate, false)]
    [InlineData(ExpertPacking.Numbered, true)]
    [InlineData(ExpertPacking.Stacked, false)]
    [InlineData(ExpertPacking.Stacked, true)]
    [InlineData(ExpertPacking.FusedGateUp, true)]
    public void OrderedExpertGroupsReduceTheInferenceFloorWithoutExposingGradients(ExpertPacking packing, bool gguf)
    {
        var config = Fixture(packing, gguf);
        var shape = config.Shape;
        var all = new LayerRange(0, shape.Layers);
        var experts = shape.Experts!;
        var read = new Workload(64, 16, SourceWeightBytes: 2)
            { PhaseWeights = true, StreamWeights = true, SliceWeightRows = true };
        var train = read with { AdapterRank = 4 };
        var one = WeightPhasePlan.Measure(shape, read, all);
        var bank = WeightPhasePlan.Measure(shape, train, all);
        Assert.Equal(one.Largest * experts.Count, bank.Largest);
        Assert.Equal(one, WeightPhasePlan.Measure(shape, read, all));
        Assert.Throws<IOException>(() => new WeightPhasePlan(new(config, train, all), one.MinimumBytes));
        Assert.Throws<IOException>(() => new WeightPhasePlan(new(config, read, all), one.MinimumBytes - 1));
        var keys = experts.Keys(experts.Prefix(0), 0);
        foreach (var job in new[] { read, train })
        {
            long minimum = PipelinePlanner.DiskBytes(shape, job, all);
            foreach (long limit in new[] { minimum, minimum + 2 * one.Largest, bank.MinimumBytes })
            {
                var plan = new WeightPhasePlan(new(config, job, all), limit);
                Assert.True(plan.FixedBytes + plan.LargestBytes <= limit);
                long reload = plan.Groups.Sum(group => group.Sum(t => t.StorageBytes(config.SourceWeightBytes))) +
                    plan.Intervals.Sum(interval => interval.Rows * interval.Stride);
                Assert.Equal(reload, WeightPhasePlan.ReloadBytes(shape, job, all, limit));
                Assert.Equal(PipelinePlanner.StoredBytes(shape, job, all), plan.FixedBytes + reload);
                Assert.Equal(plan.Part(keys.Gate), plan.Part(keys.Down));
                if (limit >= bank.MinimumBytes) continue;
                if (experts.Stacked)
                {
                    var split = Assert.IsType<WeightPhasePlan.RowPlan>(plan.RowsFor(keys.Gate));
                    Assert.Same(split, plan.RowsFor(keys.Down));
                    Assert.Equal(experts.Count, split.Rows);
                    Assert.Equal(experts.Count, Enumerable.Range(split.First, split.Count).Sum(split.HeightAt));
                    Assert.Throws<ArgumentOutOfRangeException>(() => split.Part(experts.Count));
                }
                else
                {
                    var last = experts.Keys(experts.Prefix(0), experts.Count - 1);
                    Assert.NotEqual(plan.Part(keys.Gate), plan.Part(last.Gate));
                    Assert.Equal(plan.Part(last.Gate), plan.Part(last.Down));
                }
            }
        }
    }
}
