using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Desktop.Services.Partitioning;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed class TensorSourceBindingTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RuntimeValueIsNeverFrozenIntoAnArithmeticRange(bool immutable)
    {
        var model = Model();
        var graph = model.Graph;
        graph.Input.Add(Tensor("offset", 7, 4));
        graph.Initializer.Add(new TensorProto { Name = "first", DataType = 7, Int64Data = { 7 } });
        graph.Initializer.Add(new TensorProto { Name = "end", DataType = 7, Int64Data = { -3 } });
        if (immutable)
            graph.Initializer.Add(new TensorProto { Name = "step", DataType = 7, Int64Data = { -3 } });
        else graph.Input.Add(Tensor("step", 7));
        graph.Node.Add(Op("Range", ["first", "end", "step"], "values"));
        graph.Node.Add(Op("Add", ["offset", "values"], "result"));
        graph.Output.Add(Tensor("result", 7, 4));
        var input = Input<long>("offset", [1, 2, 3, 4], 4);
        var feeds = TensorLayout.ReadInputs(immutable ? [input] : [input, Input<long>("step", [-3])]);
        var program = new OnnxGraph(model, feeds, new OnnxWeights(null), default);
        var step = program.Nodes[0];
        Assert.Equal(3, step.Inputs.Length);
        if (!immutable)
        {
            Assert.Null(step.Semantics);
            return;
        }
        var range = Assert.IsType<ArithmeticRange>(step.Semantics);
        Assert.Equal((7L, -3L, -3L), range.Integers);
        Assert.Equal(4, range.Count);
    }

    [Fact]
    public void OrdinaryOnnxConstantUsesTheSameTensorLiteralAsAten()
    {
        var model = Model();
        var graph = model.Graph;
        graph.Input.Add(Tensor("offset", 7, 3));
        var node = Op("Constant", [], "values");
        node.Attribute.Add(new AttributeProto { Name = "value_ints",
            Type = AttributeProto.Types.AttributeType.Ints, Ints = { 5, -12, 9 } });
        graph.Node.Add(node);
        graph.Node.Add(Op("Add", ["offset", "values"], "result"));
        graph.Output.Add(Tensor("result", 7, 3));
        var feeds = TensorLayout.ReadInputs([Input<long>("offset", [1, 2, 3], 3)]);
        var program = new OnnxGraph(model, feeds, new OnnxWeights(null), default);
        var literal = Assert.IsType<TensorLiteral>(program.Nodes[0].Semantics);
        Assert.Equal(TensorLiteral.Integers([3], [5, -12, 9]).Data.ToArray(), literal.Data.ToArray());
    }
}
