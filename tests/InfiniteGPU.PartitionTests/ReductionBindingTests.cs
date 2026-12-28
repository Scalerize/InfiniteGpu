using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Desktop.Services.Partitioning;
using InfiniteGPU.Formats.Onnx;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed class ReductionBindingTests
{
    [Theory]
    [InlineData("ReduceSum", 13, true)]
    [InlineData("ReduceMean", 18, true)]
    [InlineData("ReduceMean", 18, false)]
    [InlineData("ReduceSumSquare", 18, true)]
    public void AxesAreReadOnlyFromStaticInitializers(string name, int version, bool immutable)
    {
        var model = Model();
        model.OpsetImport[0].Version = version;
        var graph = model.Graph;
        graph.Input.Add(Tensor("data", 1, 2, 2));
        long[] axes = [-1];
        if (immutable)
            graph.Initializer.Add(new TensorProto { Name = "axes", DataType = 7, Dims = { 1 }, Int64Data = { axes } });
        else graph.Input.Add(Tensor("axes", 7, 1));
        var op = Op(name, ["data", "axes"], "result");
        op.Attribute.Add(Int("keepdims", 0));
        graph.Node.Add(op);
        graph.Output.Add(Tensor("result", 1, 2));
        var x = Input("data", new float[] { 1, 2, 3, 4 }, 2, 2);
        var feeds = TensorLayout.ReadInputs(immutable ? [x] : [x, Input("axes", axes, 1)]);
        var program = new OnnxGraph(model, feeds, new OnnxWeights(null), default);
        var step = Assert.Single(program.Nodes);
        Assert.Equal(2, step.Inputs.Length);
        if (!immutable)
        {
            Assert.Null(step.Semantics);
            return;
        }
        var reduction = Assert.IsType<Reduction>(step.Semantics);
        Assert.Equal(name, reduction.Kind.ToString());
        Assert.False(reduction.KeepDimensions);
        Assert.Equal(axes, reduction.Axes.ToArray());
    }

    [Fact]
    public void DynamicMissingAndInvalidAxesNeverBecomeAnImplicitFullReduction()
    {
        var node = Op("ReduceMean", ["x", "axes"], "y");
        var axes = new TensorProto { Name = "axes", DataType = 7, Dims = { 1 }, Int64Data = { 0 } };
        Assert.Null(OnnxOperations.Normalize(node, 18, 2));
        Assert.Null(OnnxOperations.Normalize(node, 17, 2, axes));
        Assert.NotNull(OnnxOperations.Normalize(node, 18, 2, axes));
        axes.Name = "other";
        Assert.Null(OnnxOperations.Normalize(node, 18, 2, axes));
        axes.Name = "axes";
        axes.Int64Data[0] = 2;
        Assert.Null(OnnxOperations.Normalize(node, 18, 2, axes));
        axes.Int64Data[0] = -3;
        Assert.Null(OnnxOperations.Normalize(node, 18, 2, axes));
        axes.Int64Data[0] = -1;
        axes.Dims[0] = 2;
        axes.Int64Data.Add(1);
        Assert.Null(OnnxOperations.Normalize(node, 18, 2, axes));
        axes.Int64Data[1] = 0;
        Assert.NotNull(OnnxOperations.Normalize(node, 18, 2, axes));
        node.Input[1] = "";
        Assert.Null(OnnxOperations.Normalize(node, 18, 2, axes));
        Assert.Empty(Assert.IsType<Reduction>(OnnxOperations.Normalize(node, 18, 2)).Axes);
        node.Attribute.Add(Int("noop_with_empty_axes", 1));
        Assert.Null(OnnxOperations.Normalize(node, 18, 2));
    }

    private static AttributeProto Int(string name, int value) =>
        new() { Name = name, Type = AttributeProto.Types.AttributeType.Int, I = value };
}
