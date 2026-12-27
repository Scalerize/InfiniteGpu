using InfiniteGPU.Desktop.Services.Partitioning;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed partial class OperatorShapeTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FusedProductTransposesMatrixAndBatchAxes(bool batch)
    {
        var node = Microsoft("FusedMatMul", ["x", "y"], Number("transBatchA", batch ? 1 : 0), Number("transB", 1));
        Compare(node, [Data("x", batch ? [3, 2, 8] : [2, 3, 8]), Data("y", 2, 5, 8)], [2, 3, 5]);
    }

    [Theory]
    [InlineData("Gelu")]
    [InlineData("BiasGelu")]
    [InlineData("FastGelu")]
    public void BiasAndActivationKeepTheDataLayout(string kernel)
    {
        bool biased = kernel != "Gelu";
        var node = Microsoft(kernel, biased ? ["x", "b"] : ["x"]);
        var input = Data("x", 2, 3, 16);
        Compare(node, biased ? [input, Data("b", 16)] : [input], [2, 3, 16]);
    }

    [Fact]
    public void NormalizeWithResidual()
    {
        var node = Microsoft("SkipLayerNormalization", ["x", "skip", "scale", "bias"]);
        Compare(node, [Data("x", 4, 3, 8), Data("skip", 4, 3, 8), Data("scale", 8), Data("bias", 8)], [4, 3, 8]);
    }

    [Fact]
    public void EmbeddedSequenceWidthComesFromTheEmbeddingTables()
    {
        var node = Microsoft("EmbedLayerNormalization", ["ids", "segments", "words", "positions", "types", "scale", "bias"]);
        node.Output.Add("mask_index");
        Compare(node, [
            Input("ids", new[] { 1, 7, 0, 3, 2, 3 }, 2, 3),
            Input("segments", new[] { 0, 0, 0, 0, 1, 1 }, 2, 3),
            Data("words", 9, 8), Data("positions", 8, 8), Data("types", 2, 8), Data("scale", 8), Data("bias", 8)
        ], [2, 3, 8]);
    }

    private static NodeProto FourBit() => Microsoft("MatMulNBits", ["x", "weights", "scales"],
        Number("K", 32), Number("N", 4), Number("bits", 4), Number("block_size", 16));

    [Fact]
    public void FourBitProjectionPreservesBatchAndSequence()
    {
        var packed = Enumerable.Range(0, 64).Select(i => (byte)(i * 13)).ToArray();
        Compare(FourBit(), [Data("x", 2, 3, 32), Input("weights", packed, 4, 2, 8), Data("scales", 8)], [2, 3, 4]);
    }

    [Fact]
    public void PackedProductsValidatePhysicalStorageBeforeAdmission()
    {
        var node = FourBit();
        node.Input.Add(["zeros", "indices", "bias"]);
        var call = new ShapeCall(new(node.Domain, node.OpType, 1), node, [
            new(1, [2, 3, 32]), new(2, [4, 2, 8]), new(1, [4, 2]), new(2, [4, 1]), new(6, [32]), new(1, [4])]);
        var rule = OperatorShapes.Standard.Bind(call.Key);
        Assert.Equal([2L, 3, 4], rule.Output(call, 0, null).Dimensions);
        var cost = rule.Estimate!(call);
        Assert.True(cost.WorkspaceBytes >= 4 * 4 * 32);
        Assert.Equal(2d * 2 * 3 * 32 * 4, cost.Work);
        CheckInvalid(0, new(1, [2, 3, 16]));
        CheckInvalid(1, new(2, [4, 2, 16]));
        CheckInvalid(2, new(1, []));
        CheckInvalid(3, new(2, [2]));
        CheckInvalid(4, new(6, [4]));
        CheckInvalid(5, new(1, [5]));
        node.Attribute.Single(a => a.Name == "block_size").I = 24;
        Assert.Throws<InvalidOperationException>(() => rule.Estimate!(call));

        void CheckInvalid(int index, TensorLayout replacement)
        {
            var broken = call with { Inputs = [.. call.Inputs] };
            broken.Inputs[index] = replacement;
            Assert.Throws<InvalidOperationException>(() => rule.Estimate!(broken));
        }
    }

    [Fact]
    public void QuantizedOutputsFollowTheirOwnZeroPointType()
    {
        var node = Op("QLinearMatMul", ["a", "sa", "za", "b", "sb", "zb", "sy", "zy"], "q");
        var call = new ShapeCall(new("", node.OpType, 10), node, [
            new(2, [1, 4, 3, 8]), new(1, []), new(2, []), new(3, [2, 1, 8, 5]), new(1, []), new(3, []),
            new(1, []), new(3, [])]);
        var result = OperatorShapes.Standard.Resolve(call.Key)(call, 0, null);
        Assert.Equal(3, result.ElementType);
        Assert.Equal([2L, 4, 3, 5], result.Dimensions);
    }

    [Theory]
    [InlineData("QLinearConv", 2)]
    [InlineData("ConvInteger", 6)]
    public void QuantizedConvolutionsKeepTheLogicalKernel(string name, int expectedType)
    {
        var node = Op(name, [], "value");
        var x = new TensorLayout(2, [2, 3, 9, 6, 8]);
        var w = new TensorLayout(3, [4, 3, 3, 1, 5]);
        var call = new ShapeCall(new("", name, 10), node, name == "ConvInteger"
            ? [x, w] : [x, new(1, []), new(2, []), w, new(1, []), new(3, []), new(1, []), new(2, [])]);
        var result = OperatorShapes.Standard.Resolve(call.Key)(call, 0, null);
        Assert.Equal(expectedType, result.ElementType);
        Assert.Equal([2L, 4, 7, 6, 4], result.Dimensions);
    }
}
