using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Desktop.Services.Partitioning;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed class QuantizedProductCostTests
{
    [Theory]
    [InlineData("QLinearConv")]
    [InlineData("ConvInteger")]
    [InlineData("QLinearMatMul")]
    public void VolumeIncludesAccumulatorsAndAllLoweredGroups(string operation)
    {
        bool image = operation != "QLinearMatMul", quantized = operation != "ConvInteger";
        var node = Op(operation, [], "y");
        if (image)
            node.Attribute.Add(new AttributeProto { Type = AttributeProto.Types.AttributeType.Int, Name = "group", I = 2 });
        TensorLayout input = image ? new(2, [4, 6, 8, 8]) : new(2, [4, 6, 27]);
        TensorLayout weights = image ? new(2, [10, 3, 3, 3]) : new(2, [27, 10]);
        var call = new ShapeCall(new("", operation, 17), node,
            quantized ? [input, new(1, []), new(2, []), weights, new(1, [10]), new(2, [10]), new(1, []), new(2, [])] :
                [input, weights]);
        var kernel = OperatorShapes.Standard.Bind(call.Key);
        var output = kernel.Output(call, 0, null);
        long elements = image ? 4 * 10 * 6 * 6 : 4 * 6 * 10;
        long lowering = image ? 4 * 2 * 6 * 6 * 27 : 0;
        var cost = kernel.Estimate!(call);
        Assert.Equal(cost, kernel.Estimate(call with { PrimaryOutput = output }));
        Assert.Equal(2d * elements * 27, cost.Work);
        Assert.True(cost.WorkspaceBytes >= lowering + input.ByteCount + weights.ByteCount +
            (quantized ? elements * sizeof(int) : 0));
    }

    [Fact]
    public void ImpossibleAccumulatorReservationCannotWrap()
    {
        const long large = 2_000_000_000;
        var call = new ShapeCall(new("", "QLinearMatMul", 17), Op("QLinearMatMul", [], "y"), [
            new(2, [large, 2]), new(1, []), new(2, []), new(2, [2, large]), new(1, []),
            new(2, []), new(1, []), new(2, [])]);
        var rule = OperatorShapes.Standard.Bind(call.Key);
        Assert.Throws<OverflowException>(() => rule.Estimate!(call));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CostIsChargedOnceEvenWhenPrimaryOutputIsOmitted(bool omitted)
    {
        var model = Model("two");
        model.Graph.Input.Add(Tensor("x", 1, 3));
        model.Graph.Node.Add(Op("Two", ["x"], omitted ? "" : "primary", "secondary"));
        model.Graph.Output.Add(Tensor("secondary", 1, 3));
        int shapes = 0, costs = 0;
        TensorLayout Output(in ShapeCall call, int index, TensorLayout? declaration)
        {
            shapes++;
            return new(1, [index == 0 ? 11 : 3]);
        }
        OperatorCost Estimate(ShapeCall call)
        {
            costs++;
            if (omitted) Assert.Null(call.PrimaryOutput);
            else Assert.Equal([11L], call.PrimaryOutput!.Value.Dimensions);
            return new(9876, 54321);
        }
        var registry = new OperatorShapes([], OperatorShapes.Standard,
            [(new OperatorKey("", "Two", 17), new ShapeBinding(Output, Estimate))]);
        var input = new Dictionary<string, TensorLayout> { ["x"] = new(1, [3]) };
        var graph = new OnnxGraph(model, input, new OnnxWeights(null), default, originalModel: model, shapes: registry);
        Assert.Equal(omitted ? 1 : 2, shapes);
        Assert.Equal(1, costs);
        var operation = Assert.Single(graph.Nodes);
        Assert.Equal(9876, operation.ExtraMemory);
        Assert.Equal(54321, operation.Work);
    }
}
