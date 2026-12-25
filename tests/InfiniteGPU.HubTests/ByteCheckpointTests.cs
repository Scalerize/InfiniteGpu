using System.Text.Json;
using InfiniteGPU.Compute.Models;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed class ByteCheckpointTests
{
    private static readonly WeightSlice Values = new("linear.weight", "", 0, 9 * 13, "F8_E4M3", [9, 13]);
    private static readonly WeightSlice Grid = new("linear.weight_scale_inv", "", 0, 12, "BF16", [3, 2]);

    [Fact]
    public void FineGrainedRequiresCompleteScaleGridIncludingPartialBlocks()
    {
        var config = JsonSerializer.SerializeToElement(new
        {
            quantization_config = new { quant_method = "fp8", fmt = "e4m3", activation_scheme = "dynamic",
                weight_block_size = new[] { 4, 8 } }
        });
        var index = new BlockMatrixIndex([Values, Grid], config);
        var block = Assert.IsType<BlockMatrix>(index.For(Values.Name));
        Assert.Same(block, index.For(Grid.Name));
        Assert.Equal(new ByteScales(4, ScaleLayout.Grid, new(ActivationPrecision.E4M3, 8)), block.Packing?.Scales);
        Assert.Throws<InvalidDataException>(() => new BlockMatrixIndex([Values], config));
        Assert.Throws<InvalidDataException>(() => new BlockMatrixIndex([Values, Grid with { Dimensions = [2, 3] }], config));
    }

    [Fact]
    public void StaticScalesAreRequiredAndBelongToTheirProjection()
    {
        var config = JsonSerializer.SerializeToElement(new
        {
            quantization_config = new { quant_method = "fp8", activation_scheme = "static" }
        });
        var scale = new WeightSlice("linear.weight_scale", "", 0, 4, "F32", []);
        var input = new WeightSlice("linear.input_scale", "", 0, 4, "F32", []);
        var index = new BlockMatrixIndex([Values, scale, input], config);
        var block = Assert.IsType<BlockMatrix>(index.For(Values.Name));
        Assert.Same(block, index.For(scale.Name));
        Assert.Same(block, index.For(input.Name));
        Assert.Equal(new ByteScales(0, ScaleLayout.Scalar, new(ActivationPrecision.E4M3, ScaleType: "F32")),
            block.Packing?.Scales);
        Assert.Throws<InvalidDataException>(() => new BlockMatrixIndex([Values, scale], config));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void CompressedChannelsDoNotImplyQuantizedActivations(bool integers, bool quantizeInput)
    {
        var values = Values with { DType = integers ? "I8" : "F8_E4M3" };
        var scale = new WeightSlice("linear.weight_scale", "", 0, 18, "BF16", [9, 1]);
        var profile = new { type = integers ? "int" : "float", num_bits = 8, symmetric = true, strategy = "channel", dynamic = false };
        var input = quantizeInput ? profile with { dynamic = true, strategy = "token" } : null;
        var group = new { weights = profile, targets = new[] { "Linear" }, input_activations = input };
        JsonElement Config(bool symmetric) => JsonSerializer.SerializeToElement(new
        {
            quantization_config = new { quant_method = "compressed-tensors", format = "naive-quantized",
                config_groups = new { projections = group with { weights = profile with { symmetric = symmetric } } } }
        });
        var index = new BlockMatrixIndex([values, scale], Config(true));
        var block = Assert.IsType<BlockMatrix>(index.For(values.Name));
        var precision = integers ? ActivationPrecision.Int8 : ActivationPrecision.E4M3;
        var expected = new ByteScales(1, ScaleLayout.Grid, quantizeInput ? new(precision) : null);
        Assert.Equal(expected, block.Packing?.Scales);
        Assert.Same(block, index.For(scale.Name));
        Assert.Throws<NotSupportedException>(() => new BlockMatrixIndex([values, scale], Config(false)));
    }
}
