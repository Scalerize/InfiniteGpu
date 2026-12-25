using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed partial class HubTransferTests
{
    [Theory]
    [InlineData("gemma2", "sfsf", false)]
    [InlineData("gemma3", "ssss", true)]
    public async Task MapsNormalizedGgufBranchesWithoutShiftingWeightsAgain(string architecture, string pattern, bool qk)
    {
        var metadata = new Dictionary<string, object>
        {
            ["attention.sliding_window"] = 8, ["attention.scale"] = 0.125f,
            ["rope.freq_base_swa"] = 5000f, ["rope.scaling.type"] = "linear",
            ["rope.scaling.factor"] = 2f, ["final_logit_softcapping"] = 20f
        };
        if (!qk) metadata.Add("attn_logit_softcapping", 40f);
        var data = GgufFile(architecture, metadata: metadata);
        var header = await GgufHeader.ReadAsync(data.Length, data.Length, false, GgufSource.View(data, 0), default);
        var archive = new GgufArchive("data.gguf", header);
        var model = archive.Config.Shape;
        Assert.Equal(pattern, model.WindowPattern);
        Assert.Equal(qk, model.QueryKeyNorm);
        Assert.Equal("linear", model.Scaling!.Kind);
        Assert.Equal(2, model.Scaling.Factor);
        Assert.Equal(20, model.Residuals!.FinalCap);
        Assert.Equal(qk ? null : 40d, model.Residuals.AttentionCap);
        Assert.Equal(5000, model.Residuals.LocalTheta);
        Assert.Equal(Math.Sqrt(8) * 0.125, model.Residuals.QueryScale);
        Assert.False(model.Residuals.UnitOffset);
        Assert.False(model.Storage!.AdjacentRotary);
        var job = new Workload(32, 4, ReturnToEmbedding: true, SourceWeightBytes: archive.Config.SourceWeightBytes);
        Assert.Equal(header.Tensors.Sum(t => t.Length), PipelinePlanner.StoredBytes(model, job, new(0, 3)) +
            PipelinePlanner.StoredBytes(model, job, new(3, 1)));
        for (int i = 0; i < model.Layers; ++i)
        foreach (var (role, key) in new[] { ("post_attention", "post_attention_norm"), ("pre_feedforward", "ffn_norm"),
                     ("post_feedforward", "post_ffw_norm") })
        {
            var slice = archive.Resolve($"model.layers.{i}.{role}_layernorm.weight");
            Assert.Equal(header.Tensors.Single(t => t.Name == $"blk.{i}.{key}.weight").Offset, slice.Offset);
        }
    }

    [Theory]
    [InlineData(0, "fsff")]
    [InlineData(1, "ssfs")]
    [InlineData(2, null)]
    [InlineData(3, null)]
    public async Task UsesTheDeclaredWindowPatternOrRefusesInvalidMetadata(int mode, string? expected)
    {
        object pattern = mode switch
        {
            0 => new byte[] { 0, 1, 0, 0 },
            1 => 3,
            2 => new byte[] { 1, 2, 1, 0 },
            _ => new byte[] { 1, 0 }
        };
        var data = GgufFile("gemma3", metadata: new Dictionary<string, object>
        {
            ["attention.sliding_window"] = 8, ["attention.sliding_window_pattern"] = pattern
        });
        async Task<string?> Read()
        {
            var header = await GgufHeader.ReadAsync(data.Length, data.Length, false, GgufSource.View(data, 0), default);
            return GgufDecoder.Bind(header).Shape.WindowPattern;
        }
        if (expected == null) await Assert.ThrowsAsync<InvalidDataException>(Read);
        else Assert.Equal(expected, await Read());
    }
}
