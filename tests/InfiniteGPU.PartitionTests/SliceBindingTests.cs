using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Desktop.Services.Partitioning;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed class SliceBindingTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PreserveOmittedAxisPositionsOnlyForFixedStarts(bool fixedStart)
    {
        var model = Model();
        var graph = model.Graph;
        graph.Input.Add(Tensor("data", 1, 2, 4));
        if (fixedStart) graph.Initializer.Add(Indices("start", 0, -1));
        else graph.Input.Add(Tensor("start", 7, 2));
        graph.Initializer.Add(Indices("end", 2, long.MinValue));
        graph.Initializer.Add(Indices("stride", 1, -2));
        graph.Node.Add(Op("Slice", ["data", "start", "end", "", "stride"], "out"));
        graph.Output.Add(Tensor("out", 1, 2, 2));
        var x = Input("data", new float[8], 2, 4);
        var inputs = TensorLayout.ReadInputs(fixedStart ? [x] : [x, Input("start", new long[] { 0, -1 }, 2)]);
        var program = new OnnxGraph(model, inputs, new OnnxWeights(null), default);
        var step = Assert.Single(program.Nodes);
        if (fixedStart)
        {
            var slice = Assert.IsType<SliceOperation>(step.Semantics);
            Assert.Equal(new long[] { 0, 1 }, slice.Axes);
            Assert.Equal(new long[] { 1, -2 }, slice.Steps);
            Assert.Equal(new long[] { 2, 2 }, slice.OutputShape([2, 4]));
        }
        else Assert.Null(step.Semantics);
    }

    private static TensorProto Indices(string name, params long[] values) =>
        new() { Name = name, DataType = 7, Dims = { values.Length }, Int64Data = { values } };
}
