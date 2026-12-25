using System.Text.Json;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed class MixedStorageTests
{
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void PhysicalStorageRemainsExactForEverySplitAndComputeMode(bool absolute, bool tied)
    {
        var config = Description(absolute, tied);
        var weights = Slices(config);
        var bound = config.BindWeights(weights.Reverse().ToArray());
        var model = JsonSerializer.Deserialize<DecoderConfig>(JsonSerializer.Serialize(bound))!;
        model.Validate();
        Assert.Equal(bound.Storage, model.Storage);
        Assert.True(model.Storage is { IsGguf: false, AdjacentRotary: false });
        var shape = model.Shape;
        long bytes = weights.Sum(t => t.Length);
        Assert.Equal(bytes, PipelinePlanner.ModelBytes(shape, 2));
        Assert.Equal(bytes, PipelinePlanner.ModelBytes(shape, 4));
        for (int k = 1; k < model.NumHiddenLayers; k++)
        {
            LayerRange[] ranges = [new(0, k), new(k, model.NumHiddenLayers - k)];
            foreach (bool reuse in tied ? new[] { true, false } : new[] { false })
            {
                var job = new Workload(64, 8, AdapterRank: 4, SourceWeightBytes: 4, ReturnToEmbedding: reuse);
                long total = 0;
                foreach (var range in ranges)
                {
                    var needed = WeightLayout.ForStage(shape, range, reuse).ToArray();
                    long stored = needed.Sum(t => weights.Single(w => w.Name == t.Name).Length);
                    foreach (var t in needed) weights.Single(w => w.Name == t.Name).Validate(t);
                    Assert.Equal(stored, PipelinePlanner.StoredBytes(shape, job, range));
                    total += stored;
                    foreach (bool stream in new[] { false, true })
                    {
                        var mode = job with { StreamWeights = stream };
                        Assert.Equal(PipelinePlanner.EstimateBytes(config.Shape, mode, range),
                            PipelinePlanner.EstimateBytes(shape, mode, range));
                    }
                }
                Assert.Equal(bytes + (tied && !reuse ? weights[0].Length : 0), total);
            }
        }
    }

    [Fact]
    public void UniformStorageOverridesTheDeclarationWithoutExtraLeaseData()
    {
        var initial = Description(false, true);
        var uniform = Slices(initial, "BF16");
        var bound = initial.BindWeights(uniform);
        Assert.Null(bound.Storage);
        Assert.Equal("bfloat16", bound.Dtype);
        Assert.Equal(uniform.Sum(t => t.Length), PipelinePlanner.ModelBytes(bound.Shape, bound.SourceWeightBytes));
    }

    [Fact]
    public void AnEncodingMismatchIsRejectedEvenAtTheSameByteWidth()
    {
        var initial = Description(true, true);
        var weights = Slices(initial);
        var shape = initial.BindWeights(weights).Shape;
        var source = weights.First(w => w.DType == "F16");
        var expected = WeightLayout.ForStage(shape, new(0, shape.Layers), false).Single(t => t.Name == source.Name);
        Assert.Throws<InvalidDataException>(() => (source with { DType = "BF16" }).Validate(expected));
        Assert.Throws<NotSupportedException>(() => initial.BindWeights(weights[1..]));
    }

    private static DecoderConfig Description(bool absolute, bool tied) => new()
    {
        ModelType = absolute ? "gpt2" : "llama", AttentionBias = absolute, MlpBias = absolute,
        Absolute = absolute ? new("transformer.", "gelu_new") : null,
        HiddenSize = 64, IntermediateSize = 192, NumHiddenLayers = 4,
        NumAttentionHeads = 4, NumKeyValueHeads = absolute ? 4 : 2, MaxPositionEmbeddings = 512,
        VocabSize = 1024, TieWordEmbeddings = tied, TorchDtype = "float32"
    };

    private static WeightSlice[] Slices(DecoderConfig model, string? uniform = null) =>
        WeightLayout.ForStage(model.Shape, new(0, model.NumHiddenLayers), false).Select((t, i) =>
        {
            string type = uniform ?? ((i % 3) switch { 0 => "BF16", 1 => "F16", _ => "F32" });
            return new WeightSlice(t.Name, "renamed.safetensors", 0, t.Elements * (type == "F32" ? 4 : 2),
                type, t.Dimensions);
        }).ToArray();
}
