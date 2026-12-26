using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed partial class HubTransferTests
{
    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, true)]
    [InlineData(false, false, true)]
    public async Task StateChannelsSelectTheSameIntervalAcrossFeatureGateRatesAndReadout(bool bias, bool tied, bool mixed)
    {
        var state = new SelectiveStateGeometry("backbone.", 16, 8, 4, bias, tied, true);
        var config = new DecoderConfig
        {
            ModelType = SelectiveStateGeometry.Implementation, StateSpace = state, NumHiddenLayers = 2,
            HiddenSize = 64, IntermediateSize = 96, NumAttentionHeads = 0, NumKeyValueHeads = 0, HeadDim = 0,
            VocabSize = 48, TieWordEmbeddings = tied, MaxPositionEmbeddings = 128
        };
        var dense = TensorStorage.Measure(config.Shape, sizeof(float));
        var types = WeightLayout.ForStage(config.Shape, new(0, 2), false)
            .Select(t => (byte)(mixed && !t.Name.EndsWith(".A_log", StringComparison.Ordinal)
                ? GgmlType.Bf16 : GgmlType.F32)).ToArray();
        config = config with { Storage = new(types, false, false) };
        var fixture = RankFixture.From(config);
        var physical = TensorStorage.Measure(config.Shape, config.SourceWeightBytes);
        using var hub = new HubClient(new Handler((req, _, _) => Task.FromResult(Slice(req, fixture.File))));
        for (int i = 0; i < 2; i++)
        {
            var slice = new TensorSlice(i, 2, 0, 0, 0, 0, 48 * i, 48) { FirstToken = i * 24, TokenCount = 24 };
            if (!mixed)
            {
                Assert.Equal(dense.Bytes(slice), physical.Bytes(slice));
                Assert.Equal(dense.NetworkBytes(slice), physical.NetworkBytes(slice));
            }
            var stage = new StageDefinition(config, new(16, 8, InferenceOnly: true), new(0, 2) { Slice = slice });
            var archive = await ReadPrivateArchive(hub, fixture.Model, stage, i);
            Assert.Equal(i == 0, archive.Contains(state.Normalization));
            Assert.Equal(tied || i == 0, archive.Contains(state.Tokens));
            Assert.Equal([tied && i == 0 ? 48L : 24L, 64L], archive.Resolve(tied ? state.Tokens : WeightLayout.Output).Dimensions);
            for (int j = 0; j < config.NumHiddenLayers; ++j)
            {
                string path = $"backbone.layers.{j}.";
                Assert.True(archive.Contains(path + "norm.weight"));
                string mixer = path + "mixer.";
                Assert.Equal(bias && i == 0, archive.Contains(mixer + "out_proj.bias"));
                Assert.Equal([48L, 1L, 4L], archive.Resolve(mixer + "conv1d.weight").Dimensions);
                Assert.Equal([48L, 16L], archive.Resolve(mixer + "A_log").Dimensions);
                Assert.Equal([40L, 48L], archive.Resolve(mixer + "x_proj.weight").Dimensions);
                Assert.Equal([48L, 8L], archive.Resolve(mixer + "dt_proj.weight").Dimensions);
                foreach (var t in archive.Tensors.Where(t => t.Name.StartsWith(mixer, StringComparison.Ordinal)))
                {
                    if (t.Name == mixer + "out_proj.bias") continue;
                    int bands = t.Name[mixer.Length..] switch
                    {
                        "in_proj.weight" or "in_proj.bias" => 2,
                        "x_proj.weight" => 40,
                        "out_proj.weight" => 64,
                        _ => 1
                    };
                    await VerifyBands(fixture.File, fixture.Weights.Single(w => w.Name == t.Name), t,
                        i, Enumerable.Repeat(1, bands).ToArray());
                }
            }
        }
    }
}
