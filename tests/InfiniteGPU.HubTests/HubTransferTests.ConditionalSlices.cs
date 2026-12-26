using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed partial class HubTransferTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ConditionalRanksSelectBothAttentionBranchesAndKeepOneGenerationHead(bool relative, bool variant)
    {
        const string root = "model.decoder.", tokens = "model.shared.weight";
        var cross = new CrossAttentionGeometry(root, tokens, variant ? tokens : "lm_head.weight", 24, 2, 1,
            false, relative || !variant, !relative && variant, true, relative ? "" : "\u1fff\u1fdd",
            !relative && variant, !relative && variant ? 2 : 0)
        {
            VariableRows = relative || variant,
            Relative = relative ? new(48, 128, variant, variant, variant, 4) : null
        };
        var config = new DecoderConfig
        {
            ModelType = CrossAttentionGeometry.Implementation, NumHiddenLayers = 2,
            HiddenSize = 64, IntermediateSize = 128, NumAttentionHeads = 4, NumKeyValueHeads = 4,
            HeadDim = relative ? 12 : 16, AttentionBias = !relative, MlpBias = !relative,
            MaxPositionEmbeddings = 128, VocabSize = 48, TieWordEmbeddings = variant,
            CrossAttention = cross, Generation = new() { DecoderStartTokenId = 1 }
        };
        var types = WeightLayout.ForStage(config.Shape, new(0, 2), false)
            .Select(t => (byte)(t.Name.EndsWith(RelativeDecoderProjection.Table, StringComparison.Ordinal)
                ? GgmlType.F32 : GgmlType.Bf16)).ToArray();
        config = config with { Storage = new(types, false, false) };
        var fixture = RankFixture.From(config);
        using var hub = new HubClient(new Handler((req, _, _) => Task.FromResult(Slice(req, fixture.File))));
        for (int i = 0; i < 3; i++)
        {
            int heads = i == 2 ? 0 : 2;
            var slice = new TensorSlice(i, 3, 2 * i, heads, 2 * i, heads, 32 * i, i == 2 ? 64 : 32);
            var stage = new StageDefinition(config, new(16, 8, InferenceOnly: true), new(0, 2) { Slice = slice });
            var archive = await ReadPrivateArchive(hub, fixture.Model, stage, i);
            Assert.Equal(i == 0, archive.Contains(tokens));
            Assert.Equal(i == 0, archive.Contains(cross.Head));
            Assert.Equal(i == 0 && cross.LogitBias, archive.Contains("final_logits_bias"));
            Assert.Equal(i == 0 && !relative, archive.Contains(root + "embed_positions.weight"));
            for (int j = 0; j < 2; j++)
            {
                var layer = cross.Layer(j);
                var table = layer + RelativeDecoderProjection.Table;
                var ffn = layer + (relative ? "layer.2.DenseReluDense.wo.weight" : "fc2.weight");
                Assert.Equal([64L, slice.Neurons], archive.Resolve(ffn).Dimensions);
                Assert.True(archive.Contains(layer + (relative ? "layer.2.layer_norm.weight" : "final_layer_norm.weight")));
                Assert.Equal(i == 0 && !relative, archive.Contains(layer + "fc2.bias"));
                Assert.Equal(relative && i < 2 && (j == 0 || variant), archive.Contains(table));
                if (archive.Contains(table))
                {
                    var target = archive.Resolve(table);
                    Assert.Equal([48L, 2L], target.Dimensions);
                    await VerifyBands(fixture.File, fixture.Weights.Single(t => t.Name == table), target,
                        i, Enumerable.Repeat(1, 48).ToArray());
                }
                foreach (var branch in relative ? new[] { "layer.0.SelfAttention.", "layer.1.EncDecAttention." }
                             : new[] { "self_attn.", "encoder_attn." })
                {
                    var prefix = layer + branch;
                    var output = prefix + (relative ? "o.weight" : "out_proj.weight");
                    Assert.Equal(!relative && i == 0, archive.Contains(prefix + "out_proj.bias"));
                    Assert.Equal(i < 2, archive.Contains(output));
                    if (i == 2) continue;
                    var target = archive.Resolve(output);
                    Assert.Equal([64L, relative ? 24L : 32L], target.Dimensions);
                    await VerifyBands(fixture.File, fixture.Weights.Single(t => t.Name == output), target,
                        i, Enumerable.Repeat(1, 64).ToArray());
                }
            }
        }
    }
}
