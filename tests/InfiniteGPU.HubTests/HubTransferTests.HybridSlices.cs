using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed partial class HubTransferTests
{
    [Theory]
    [InlineData(false, ProjectionStorage.BFloat, false)]
    [InlineData(true, ProjectionStorage.BFloat, true)]
    [InlineData(true, ProjectionStorage.MxFp8, false)]
    [InlineData(false, ProjectionStorage.NvFp4WithVectorInput, false)]
    [InlineData(true, ProjectionStorage.BFloat, false, true)]
    [InlineData(true, ProjectionStorage.MxFp8, false, true)]
    [InlineData(true, ProjectionStorage.BFloat, true, true)]
    public async Task HybridRanksPreserveGatedFiltersHeadsAndPackedWidths(bool tied, ProjectionStorage encoding, bool packed,
        bool feedback = false)
    {
        const string prefix = "custom.language_model.";
        const string tokens = prefix + "embed_tokens.weight";
        string head = tied ? tokens : prefix + "lm_head.weight";
        var geometry = new HybridGeometry(64, 128, 4, 2, 16, 128, "cfcs", 3, 5, 1e-5, 10000, 1000,
            .5, 1, tied, tied, true, false, 1) { ChannelsLast = !tied };
        var logical = new List<TensorShape> { new(tokens, [48, 64]) };
        for (int i = 0; i < 4; i++)
            logical.AddRange(WeightLayout.HybridBlock(geometry, prefix + $"layers.{i}.", i));
        logical.Add(new(prefix + "embedding_norm.weight", [64]));
        HybridFeedbackGeometry? codesHead = null;
        if (feedback)
        {
            var depth = geometry with { Width = 32, Expansion = 64, Heads = 2, KeyValueHeads = 1, Operators = "ff" };
            codesHead = new(new(depth, 4, 32, 31, 64, "2,2"), "custom.", 2, 20, null, null, null, null,
                new(false), CodebookSampling.Greedy);
            logical.AddRange(WeightLayout.HybridCodes(codesHead));
        }
        else if (!tied) logical.Add(new(head, [48, 64]));
        var codes = logical.Select(t => (char)('A' + (int)(t.Dimensions.Length == 2 ? encoding : ProjectionStorage.Float)));
        var hybrid = new HybridTextGeometry(geometry, prefix, head, 48, new string(codes.ToArray())) { Feedback = codesHead };
        if (packed)
        {
            var table = new PackingTable(new byte[logical.Count], new int[logical.Count])
            {
                Orders = new byte[logical.Count], Profiles = [new(2, ScaleLayout.Grid)]
            };
            for (int i = 0; i < logical.Count; ++i)
            {
                if (logical[i].Dimensions.Length != 2) continue;
                table.Bits[i] = 8;
                table.Groups[i] = 16;
                table.Orders[i] = (byte)PackingOrder.FineGrainedFp8;
            }
            hybrid = hybrid with { Packing = table };
        }
        var config = new DecoderConfig
        {
            ModelType = HybridTextGeometry.Implementation, NumHiddenLayers = 4,
            HiddenSize = 64, IntermediateSize = 128, NumAttentionHeads = 4, NumKeyValueHeads = 2, HeadDim = 16,
            MaxPositionEmbeddings = 128, VocabSize = 48, TieWordEmbeddings = tied,
            SlidingWindow = 5, RmsNormEps = geometry.Epsilon, Hybrid = hybrid
        };
        var fixture = RankFixture.From(config);
        FillScales(fixture, 16);
        using var hub = new HubClient(new Handler((req, _, _) => Task.FromResult(Slice(req, fixture.File))));
        for (int i = 0; i < 3; i++)
        {
            int keys = i == 2 ? 0 : 1;
            var slice = new TensorSlice(i, 3, i * 2, keys * 2, i, keys, i * 32, i == 2 ? 64 : 32);
            if (!feedback) slice = slice with { FirstToken = i * 16, TokenCount = 16 };
            var stage = new StageDefinition(config, new(16, 8, InferenceOnly: true), new(0, 4) { Slice = slice });
            var archive = await ReadPrivateArchive(hub, fixture.Model, stage, i);
            if (codesHead != null)
            {
                Assert.Equal(i == 0, archive.Contains(tokens));
                foreach (var t in WeightLayout.HybridCodes(codesHead)) Assert.Equal(i == 0, archive.Contains(t.Name));
            }
            else Assert.Equal(tied && i == 0 ? 48L : 16L, archive.Resolve(head).Dimensions[0]);
            Assert.Equal(i == 0, archive.Contains(prefix + "embedding_norm.weight"));
            const string conv = prefix + "layers.0.conv.";
            Assert.Equal(i == 0, archive.Contains(conv + "out_proj.bias"));
            Assert.True(archive.Contains(prefix + "layers.0.ffn_norm.weight"));
            Assert.Equal(tied, archive.Contains(prefix + "layers.0.post_ffn_norm.weight"));
            Assert.Equal(keys != 0, archive.Contains(prefix + "layers.0.operator_norm.weight"));
            Assert.Equal(keys != 0 && tied, archive.Contains(prefix + "layers.0.post_operator_norm.weight"));
            Assert.Equal(keys != 0, archive.Contains(conv + "in_proj.weight"));
            foreach (bool stream in new[] { true, false })
            {
                var job = stage.Workload with { StreamWeights = stream };
                var assigned = WeightLayout.ForStage(config.Shape, stage.Layers, false);
                long resident = assigned.Where(t => t.Name.StartsWith(prefix + "layers.", StringComparison.Ordinal) &&
                    (t.Name.EndsWith(".weight", StringComparison.Ordinal) || t.Name.EndsWith(".bias", StringComparison.Ordinal)) &&
                    (t.Dimensions.Length != 2 || !stream && !hybrid.Compressed)).Sum(t => t.Elements);
                if (i == 0) resident += 64;
                if (codesHead != null)
                {
                    if (i == 0) resident += WeightLayout.HybridCodes(codesHead)
                        .Where(t => t.Name != "custom.codebook_embedding.weight" &&
                            (t.Dimensions.Length != 2 || !stream && !hybrid.Compressed)).Sum(t => t.Elements);
                }
                else if (!stream && (!hybrid.Compressed || tied && i == 0)) resident += 16 * 64;
                long calibration = encoding == ProjectionStorage.NvFp4WithVectorInput ? 2 * 8 * 64 * sizeof(float) : 0;
                Assert.Equal(resident * job.WeightBytes + 3L * PipelinePlanner.ConversionBufferBytes + calibration,
                    hybrid.SliceBytes(config.Shape, job, slice));
            }
            if (keys == 0) continue;
            Assert.Equal(32L, archive.Resolve(conv + "conv.weight").Dimensions[0]);
            if (tied) Assert.Equal(2L, archive.Resolve(prefix + "layers.1.self_attn.gate_proj.weight").Dimensions[0]);
            foreach (var t in archive.Tensors.Where(t => t.Name.StartsWith(conv, StringComparison.Ordinal)))
            {
                var source = fixture.Weights.Single(w => w.Name == t.Name);
                if (source.Length == t.Length) continue;
                int bands = t.Name.Contains("in_proj.", StringComparison.Ordinal) ? 3 :
                    t.Name.Contains("out_proj.", StringComparison.Ordinal) ? (int)t.Dimensions[0] : 1;
                await VerifyBands(fixture.File, source, t, i, Enumerable.Repeat(1, bands).ToArray());
            }
        }
    }
}
