using Google.Protobuf;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed partial class CommonBindingTests
{
    [Fact]
    public void RecheckCoordinatesEvenWhenInputOrderOrOnlyContentsChange()
    {
        var model = Model("gather");
        var graph = model.Graph;
        graph.Input.Add(Tensor("data", 1, 2, 2));
        graph.Input.Add(Tensor("indices", 7, 2, 1));
        graph.Output.Add(Tensor("output", 1, 2, 2));
        graph.Node.Add(Op("GatherND", ["data", "indices"], "output"));
        var source = model.ToByteArray();
        var admission = new ExecutionAdmission(source, Budget, Budget, default, prepareDirectMl: true);
        var data = Input<float>("data", [-3f, 4f, 11f, 7f], 2, 2);
        NamedOnnxValue Indices(long a, long b) => Input<long>("indices", [a, b], 2, 1);
        NamedOnnxValue[] feeds = [Indices(1, -2), data];
        admission.Verify(feeds, default);
        var program = Assert.IsType<byte[]>(admission.CommonModel);
        EqualResults(source, program, feeds);
        Assert.Throws<InvalidDataException>(() => admission.Verify([data, Indices(2, 0)], default));
        Assert.Null(admission.CommonModel);
        Assert.Throws<InvalidDataException>(() => admission.Verify([Indices(0, -3), data], default));
        feeds = [data, Indices(0, 0)];
        admission.Verify(feeds, default);
        Assert.Same(program, admission.CommonModel);
        EqualResults(source, program, feeds);
        using var stopped = new CancellationTokenSource();
        stopped.Cancel();
        Assert.Throws<OperationCanceledException>(() => admission.Verify(feeds, stopped.Token));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CheckTypedAndRawWeightsAlongsideNamedInputs(bool raw)
    {
        var model = Model("scatter");
        var graph = model.Graph;
        graph.Input.Add(Tensor("data", 1, 2, 2));
        graph.Input.Add(Tensor("updates", 1, 2, 2));
        graph.Output.Add(Tensor("output", 1, 2, 2));
        var index = new TensorProto { Name = "indices", DataType = 7, Dims = { 2, 2 } };
        if (raw)
            index.RawData = ByteString.CopyFrom(new long[] { 1, 0, 0, 1 }.SelectMany(BitConverter.GetBytes).ToArray());
        else index.Int64Data.Add([1L, 0, 0, 1]);
        graph.Initializer.Add(index);
        graph.Node.Add(Op("ScatterElements", ["data", "indices", "updates"], "output"));
        var source = model.ToByteArray();
        var admission = new ExecutionAdmission(source, Budget, Budget, default);
        NamedOnnxValue[] feeds = [Input<float>("updates", [2f, 1f, 3f, 7f], 2, 2),
            Input<float>("data", [9f, 3f, 11f, 8f], 2, 2)];
        admission.Verify(feeds, default);
        var emitted = Assert.IsType<byte[]>(admission.CommonModel);
        EqualResults(source, emitted, feeds);
        Assert.Equal(index, Assert.Single(ModelProto.Parser.ParseFrom(emitted).Graph.Initializer, t => t.Name == "indices"));
        index.RawData = ByteString.Empty;
        index.Int64Data.Clear();
        index.Int64Data.Add([0L, 1, 0, 1]);
        var repeated = new ExecutionAdmission(model.ToByteArray(), Budget, Budget, default);
        Assert.Throws<InvalidDataException>(() => repeated.Verify(feeds, default));
        Assert.Null(repeated.CommonModel);
        admission.Verify(feeds, default);
        Assert.Same(emitted, admission.CommonModel);
    }

    [Fact]
    public void CheckEveryScaleInAPerChannelDequantization()
    {
        // Exceed the vector metadata used by shape inference. Only the data validation
        // path can catch a changed scale with the same shape beyond that prefix.
        const int channels = TensorLayout.MaxRank + 1;
        var model = Model("scales");
        var graph = model.Graph;
        graph.Input.Add(Tensor("quantized", 2, 1, channels));
        graph.Input.Add(Tensor("scale", 1, channels));
        graph.Output.Add(Tensor("output", 1, 1, channels));
        graph.Node.Add(Op("DequantizeLinear", ["quantized", "scale"], "output"));
        var source = model.ToByteArray();
        var admission = new ExecutionAdmission(source, Budget, Budget, default);
        var values = Enumerable.Range(1, channels).Select(i => (byte)i).ToArray();
        var scale = Enumerable.Repeat(0.125f, channels).ToArray();
        NamedOnnxValue[] Feeds() => [Input<byte>("quantized", values, 1, channels),
            Input<float>("scale", scale, channels)];
        admission.Verify(Feeds(), default);
        var emitted = Assert.IsType<byte[]>(admission.CommonModel);
        EqualResults(source, emitted, Feeds());
        foreach (float invalid in new float[] { 0, -1, float.NaN, float.PositiveInfinity })
        {
            scale[^1] = invalid;
            Assert.Throws<InvalidDataException>(() => admission.Verify(Feeds(), default));
            Assert.Null(admission.CommonModel);
        }
        scale[^1] = 2;
        admission.Verify(Feeds(), default);
        Assert.Same(emitted, admission.CommonModel);
        EqualResults(source, emitted, Feeds());
    }
}
