using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed partial class HubTransferTests
{
    [Theory]
    [InlineData(ExpertPacking.Separate, true, false)]
    [InlineData(ExpertPacking.Numbered, true, false)]
    [InlineData(ExpertPacking.Stacked, false, false)]
    [InlineData(ExpertPacking.FusedGateUp, false, false)]
    [InlineData(ExpertPacking.Stacked, true, true)]
    [InlineData(ExpertPacking.FusedGateUp, true, true)]
    public async Task ExpertIntervalsPreserveEveryRouteAndGateHalf(ExpertPacking packing, bool suffix, bool compressed)
    {
        var route = new ExpertGeometry(3, 2, 64, 96, "ed", packing, true, "silu",
            SparsePrefix: packing == ExpertPacking.Numbered, WeightSuffix: suffix)
        {
            Sigmoid = true, CorrectionBias = true
        };
        var config = new DecoderConfig
        {
            ModelType = ExpertGeometry.Implementation, NumHiddenLayers = 2, HiddenSize = 64, IntermediateSize = 96,
            NumAttentionHeads = 4, NumKeyValueHeads = 2, MaxPositionEmbeddings = 128, VocabSize = 48, Experts = route
        };
        var logical = WeightLayout.ForStage(config.Shape, new(0, 2), false).ToArray();
        int n = logical.Length;
        var formats = new PackingTable(new byte[n], new int[n])
        {
            Orders = new byte[n], Profiles = [new(8, ScaleLayout.Grid)]
        };
        if (compressed)
            for (int i = 0; i < n; i++)
            {
                if (logical[i].Dimensions.Length < 2 || !logical[i].Name.Contains("expert", StringComparison.Ordinal)) continue;
                formats.Bits[i] = 8;
                formats.Groups[i] = 16;
                formats.Orders[i] = (byte)PackingOrder.FineGrainedFp8;
            }
        config = config with
        {
            Storage = new(Enumerable.Repeat((byte)GgmlType.F32, n).ToArray(), false, false) { Packing = compressed ? formats : null }
        };
        var fixture = RankFixture.From(config);
        Assert.Equal(compressed ? 48 : 3, TensorAlignment.For(config.Shape)!.Value.Neurons);
        using var hub = new HubClient(new Handler((req, _, _) => Task.FromResult(Slice(req, fixture.File))));
        for (int i = 0; i < 2; i++)
        {
            bool output = compressed && packing == ExpertPacking.FusedGateUp;
            var slice = output ? new TensorSlice(i, 2, 4 * i, i == 0 ? 4 : 0, 2 * i, i == 0 ? 2 : 0, i * 48, 48)
                { FirstToken = i * 16, TokenCount = i == 0 ? 16 : 32 } :
                new TensorSlice(i, 2, 2 * i, 2, i, 1, i * 48, 48);
            var range = new LayerRange(0, 2) { Slice = slice };
            var stage = new StageDefinition(config, new(16, 8, InferenceOnly: true), range);
            var archive = await ReadPrivateArchive(hub, fixture.Model, stage, i);
            string root = route.Prefix(0);
            Assert.Equal(i == 0, archive.Contains(root + "gate.weight"));
            Assert.Equal(i == 0, archive.Contains(root + "gate.e_score_correction_bias"));
            Assert.True(archive.Contains(root + "shared_expert_gate.weight"));
            if (output)
            {
                Assert.Equal([slice.TokenCount, 64L], archive.Resolve(WeightLayout.Output).Dimensions);
                Assert.Equal(i == 0, archive.Contains("model.layers.0.self_attn.q_proj.weight"));
            }
            Assert.Equal([48L, 64L], archive.Resolve(root + route.SharedPrefix + "up_proj.weight").Dimensions);
            Assert.Equal([64L, 48L], archive.Resolve(root + route.SharedPrefix + "down_proj.weight").Dimensions);
            for (int j = 0; j < (route.Stacked ? 1 : route.Count); j++)
            {
                var keys = route.Keys(root, j);
                int planes = (route.Stacked ? route.Count : 1) * (keys.Up == null ? 2 : 1);
                await AssertStripes(keys.Gate, planes);
                if (keys.Up != null) await AssertStripes(keys.Up, route.Stacked ? route.Count : 1);
                await AssertStripes(keys.Down, (route.Stacked ? route.Count : 1) * 64);
                if (!compressed) continue;
                await AssertStripes(keys.Gate + "_scale_inv", planes);
                await AssertStripes(keys.Down + "_scale_inv", route.Count * 8);
            }

            async Task AssertStripes(string name, int groups)
            {
                var local = archive.Resolve(name);
                var original = fixture.Weights.Single(t => t.Name == local.Name);
                var data = await File.ReadAllBytesAsync(local.File);
                Assert.Equal(original.Length / 2, local.Length);
                int count = (int)local.Length / groups;
                for (int p = 0; p < groups; p++)
                    Assert.Equal(fixture.File.AsSpan((int)original.Offset + (2 * p + i) * count, count).ToArray(),
                        data.AsSpan((int)local.Offset + p * count, count).ToArray());
            }
        }
    }
}
