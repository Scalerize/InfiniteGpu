using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Desktop.Services.Partitioning;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed class ResizeBindingTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OnlyImmutableSizesAndUnambiguousEmptyOptionalInputsCanBind(bool immutable)
    {
        var model = Model();
        var graph = model.Graph;
        graph.Input.Add(Tensor("data", 1, 1, 2, 3, 5));
        long[] sizes = [1, 2, 6, 20];
        if (immutable)
            graph.Initializer.Add(new TensorProto { Name = "sizes", DataType = 7, Dims = { 4 }, Int64Data = { sizes } });
        else graph.Input.Add(Tensor("sizes", 7, 4));
        graph.Node.Add(Op("Resize", ["data", "", "", "sizes"], "out"));
        graph.Output.Add(Tensor("out", 1, 1, 2, 6, 20));
        var x = Input("data", new float[30], 1, 2, 3, 5);
        var feeds = TensorLayout.ReadInputs(immutable ? [x] : [x, Input("sizes", sizes, 4)]);
        var program = new OnnxGraph(model, feeds, new OnnxWeights(null), default);
        var step = Assert.Single(program.Nodes);
        if (immutable)
        {
            var resize = Assert.IsType<NearestResize>(step.Semantics);
            Assert.True(resize.BySize);
            Assert.Equal(sizes, resize.OutputShape([1, 2, 3, 5]));
        }
        else Assert.Null(step.Semantics);
    }
}
