using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Desktop.Services.Partitioning;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed class ColumnBindingTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FoldingRequiresImmutableSpatialTensors(bool immutable)
    {
        var model = Model();
        model.OpsetImport[0].Version = 18;
        var graph = model.Graph;
        graph.Input.Add(Tensor("data", 1, 1, 4, 4));
        long[] size = [3, 3];
        if (immutable)
            graph.Initializer.Add(new TensorProto { Name = "image", DataType = 7, Dims = { 2 }, Int64Data = { size } });
        else graph.Input.Add(Tensor("image", 7, 2));
        graph.Initializer.Add(new TensorProto { Name = "kernel", DataType = 7, Dims = { 2 }, Int64Data = { 2, 2 } });
        graph.Node.Add(Op("Col2Im", ["data", "image", "kernel"], "out"));
        graph.Output.Add(Tensor("out", 1, 1, 1, 3, 3));
        var x = Input("data", new float[16], 1, 4, 4);
        var feeds = TensorLayout.ReadInputs(immutable ? [x] : [x, Input("image", size, 2)]);
        var program = new OnnxGraph(model, feeds, new OnnxWeights(null), default);
        var step = Assert.Single(program.Nodes);
        if (immutable)
        {
            var projection = Assert.IsType<ImageColumns>(step.Semantics);
            Assert.True(projection.Fold);
            Assert.Equal((2L, 2L), projection.Grid(3, 3));
            Assert.Equal(4L, projection.Area);
        }
        else Assert.Null(step.Semantics);
    }
}
