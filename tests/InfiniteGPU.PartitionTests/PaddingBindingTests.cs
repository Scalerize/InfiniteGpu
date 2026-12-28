using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Desktop.Services.Partitioning;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed class PaddingBindingTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OnlyImmutableCountsWithPositionalOmissionsCanBind(bool immutable)
    {
        var model = Model();
        model.OpsetImport[0].Version = 18;
        var graph = model.Graph;
        graph.Input.Add(Tensor("data", 1, 2, 4));
        if (immutable)
            graph.Initializer.Add(new TensorProto { Name = "counts", DataType = 7, Dims = { 2 }, Int64Data = { 1, 2 } });
        else graph.Input.Add(Tensor("counts", 7, 2));
        graph.Initializer.Add(new TensorProto { Name = "axis", DataType = 7, Dims = { 1 }, Int64Data = { -1 } });
        graph.Node.Add(Op("Pad", ["data", "counts", "", "axis"], "out"));
        graph.Output.Add(Tensor("out", 1, 2, 7));
        var input = Input("data", new float[8], 2, 4);
        var feeds = TensorLayout.ReadInputs(immutable ? [input] : [input, Input("counts", new long[] { 1, 2 }, 2)]);
        var program = new OnnxGraph(model, feeds, new OnnxWeights(null), default);
        var step = Assert.Single(program.Nodes);
        if (immutable)
        {
            var pad = Assert.IsType<TensorPadding>(step.Semantics);
            Assert.Equal(new long[] { 0, 1, 0, 2 }, pad.Pads);
            Assert.Equal([2L, 7L], pad.OutputShape([2L, 4L]));
        }
        else Assert.Null(step.Semantics);
    }
}
