using Google.Protobuf;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using InfiniteGPU.Desktop.Services.Inference;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed class BatchCoordinateTests
{
    private static readonly float[] Samples = Enumerable.Range(1, 20).Select(i => (float)i).ToArray();
    private static NamedOnnxValue[] Inputs() => [Input("x", Samples, 5, 4)];

    private static ModelProto Coordinates()
    {
        var model = Model("independent_indexed_updates");
        var graph = model.Graph;
        graph.Input.Add(Tensor("x", 1, "batch", 4));
        graph.Output.Add(Tensor("y", 1, "batch", 4));
        graph.Initializer.Add(new TensorProto { Name = "zero", DataType = 7, Int64Data = { 0 } });
        graph.Initializer.Add(new TensorProto { Name = "one", DataType = 7, Int64Data = { 1 } });
        graph.Initializer.Add(new TensorProto { Name = "last", DataType = 7, Dims = { 1 }, Int64Data = { -1 } });
        graph.Initializer.Add(new TensorProto { Name = "cols", DataType = 7, Dims = { 4 }, Int64Data = { 0, 1, 2, 3 } });
        graph.Node.Add(Op("Shape", ["x"], "shape"));
        graph.Node.Add(Op("Gather", ["shape", "zero"], "batch-count"));
        graph.Node.Add(Op("Range", ["zero", "batch-count", "one"], "ordinal"));
        graph.ValueInfo.Add(Tensor("ordinal", 7, "batch"));
        graph.Node.Add(Op("Unsqueeze", ["ordinal", "last"], "rows"));
        graph.Node.Add(Op("Expand", ["rows", "shape"], "all-rows"));
        graph.Node.Add(Op("Expand", ["cols", "shape"], "all-columns"));
        graph.Node.Add(Op("Unsqueeze", ["all-rows", "last"], "first-coordinate"));
        graph.Node.Add(Op("Unsqueeze", ["all-columns", "last"], "second-coordinate"));
        var coordinates = Op("Concat", ["first-coordinate", "second-coordinate"], "coordinates");
        coordinates.Attribute.Add(new AttributeProto { Name = "axis", Type = AttributeProto.Types.AttributeType.Int, I = -1 });
        graph.Node.Add(coordinates);
        graph.Node.Add(Op("Neg", ["x"], "negative"));
        graph.Node.Add(Op("ScatterND", ["x", "coordinates", "negative"], "y"));
        return model;
    }

    [Fact]
    public void IdentityRowCoordinatesPreserveEachSampleWhenBatchesAreUneven()
    {
        var model = Coordinates().ToByteArray();
        var inputs = Inputs();
        var stages = Compiler.Compile(model, inputs, 64 << 10, 3, microBatchCount: 2);
        var combined = new List<float>();
        for (int batch = 0; batch < 2; ++batch)
        {
            var feeds = InferenceTensors.Slice(inputs, batch, 2).ToArray();
            combined.AddRange(Inference.Compare(model, stages, feeds)["y"].AsTensor<float>());
        }
        Assert.Equal(Samples.Select(i => -i), combined);
    }

    [Theory]
    [InlineData("wrong-axis")]
    [InlineData("shifted")]
    [InlineData("exposed")]
    [InlineData("slice-batch")]
    public void RejectsUnprovenAddressingAndLocalOrdinalLeaks(string fault)
    {
        var model = Coordinates();
        var graph = model.Graph;
        switch (fault)
        {
            case "wrong-axis":
                var concat = graph.Node.Single(n => n.OpType == "Concat");
                concat.Input[0] = "second-coordinate";
                concat.Input[1] = "first-coordinate";
                break;
            case "shifted":
                // Preserve the advertised vector length. A shifted interval with
                // an unchanged end is already invalid during Range shape analysis.
                var interval = graph.Node.Single(n => n.OpType == "Range");
                graph.Node.Insert(graph.Node.IndexOf(interval), Op("Add", ["batch-count", "one"], "shifted-end"));
                interval.Input[0] = "one";
                interval.Input[1] = "shifted-end";
                break;
            case "exposed":
                graph.Output.Add(Tensor("ordinal", 7, "batch"));
                graph.ValueInfo.Clear();
                break;
            case "slice-batch":
                graph.Initializer.Add(new TensorProto { Name = "start", DataType = 7, Dims = { 1 }, Int64Data = { 0 } });
                graph.Initializer.Add(new TensorProto { Name = "stop", DataType = 7, Dims = { 1 }, Int64Data = { 3 } });
                graph.Node.Add(Op("Slice", ["y", "start", "stop"], "head"));
                graph.Output.Add(Tensor("head", 1, "batch", 4));
                break;
        }
        Assert.Throws<NotSupportedException>(() => Compiler.Compile(model.ToByteArray(), Inputs(), 64 << 10, 3, microBatchCount: 2));
    }

    [Fact]
    public void ConditionalExpandOnlyAcceptsABatchIndependentSentinel()
    {
        var model = Model("conditional_shape");
        var graph = model.Graph;
        graph.Input.Add(Tensor("x", 1, "batch", 4));
        graph.Output.Add(Tensor("y", 1, "batch", 4));
        graph.Initializer.Add(new TensorProto { Name = "sentinel", DataType = 7, Int64Data = { -1 } });
        graph.Initializer.Add(new TensorProto { Name = "one", DataType = 7, Int64Data = { 1 } });
        graph.Initializer.Add(new TensorProto { Name = "value", DataType = 1, FloatData = { 42f } });
        graph.Node.Add(Op("Shape", ["x"], "shape"));
        graph.Node.Add(Op("Equal", ["shape", "sentinel"], "mask"));
        graph.Node.Add(Op("Where", ["mask", "one", "shape"], "pattern"));
        graph.Node.Add(Op("Expand", ["value", "pattern"], "y"));
        Assert.Single(Compiler.Compile(model.ToByteArray(), Inputs(), 64 << 10, 1, microBatchCount: 2));
        // A test for batch == 2 would succeed only in the smaller shard.
        graph.Initializer[0].Int64Data[0] = 2;
        Assert.Throws<NotSupportedException>(() => Compiler.Compile(model.ToByteArray(), Inputs(), 64 << 10, 1, microBatchCount: 2));
    }
}
