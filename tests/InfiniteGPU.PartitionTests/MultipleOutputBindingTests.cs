using Google.Protobuf;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;
using Type = Onnx.AttributeProto.Types.AttributeType;

namespace InfiniteGPU.PartitionTests;

public sealed class MultipleOutputBindingTests
{
    private const int Budget = 8 << 20;

    [Fact]
    public void OneCalibrationProducesBytesAndBothScalarParametersForReuse()
    {
        var model = Model("dynamic");
        var graph = model.Graph;
        graph.Input.Add(Tensor("data", 1, 2, 2));
        graph.Node.Add(Op("DynamicQuantizeLinear", ["data"], "values", "scale", "offset"));
        graph.Node.Add(Op("DequantizeLinear", ["values", "scale", "offset"], "roundtrip"));
        graph.Output.Add(Tensor("scale", 1));
        graph.Output.Add(Tensor("roundtrip", 1, 2, 2));
        graph.Output.Add(Tensor("offset", 2));
        graph.Output.Add(Tensor("values", 2, 2, 2));
        var graph2 = Compare(model, [Input<float>("data", [-3f, .5f, 4f, 11f], 2, 2)]);
        var quantization = Assert.Single(graph2.Node, node => node.OpType == "DynamicQuantizeLinear");
        Assert.Equal(new[] { "values", "scale", "offset" }, quantization.Output.ToArray());
    }

    [Theory]
    [InlineData(11)]
    [InlineData(17)]
    [InlineData(18)]
    public void SplitIntervalsKeepUnevenWidthsAndLaterUses(int version)
    {
        var model = Model("split");
        model.OpsetImport[0].Version = version;
        var graph = model.Graph;
        graph.Input.Add(Tensor("source", 1, 2, 7));
        var op = Op("Split", ["source"], "first", "middle", "last");
        op.Attribute.Add(new AttributeProto { Type = Type.Int, Name = "axis", I = -1 });
        if (version < 13) op.Attribute.Add(new AttributeProto { Type = Type.Ints, Name = "split", Ints = { 2, 3, 2 } });
        else if (version < 18)
        {
            op.Input.Add("widths");
            graph.Initializer.Add(new TensorProto { Name = "widths", DataType = 7, Dims = { 3 }, Int64Data = { 2, 3, 2 } });
        }
        else op.Attribute.Add(new AttributeProto { Type = Type.Int, Name = "num_outputs", I = 3 });
        graph.Node.Add(op);
        graph.Node.Add(Op("Add", ["middle", "middle"], "doubled"));
        graph.Output.Add(Tensor("last", 1, 2, version < 18 ? 2 : 1));
        graph.Output.Add(Tensor("doubled", 1, 2, 3));
        graph.Output.Add(Tensor("first", 1, 2, version < 18 ? 2 : 3));
        var graph2 = Compare(model, [Input<float>("source", Enumerable.Range(1, 14).Select(i => (float)i).ToArray(), 2, 7)]);
        Assert.Equal(3, graph2.Node.Count(n => n.OpType == "Slice"));
        Assert.Equal(new[] { "middle", "middle" }, graph2.Node[^1].Input.ToArray());
    }

    [Theory]
    [InlineData(10)]
    [InlineData(18)]
    public void RankingComputesBothResultsOnceEvenWhenRequestedInReverseOrder(int version)
    {
        var model = Model("rank");
        model.OpsetImport[0].Version = version;
        var graph = model.Graph;
        graph.Input.Add(Tensor("data", 1, 2, 5));
        graph.Initializer.Add(new TensorProto { Name = "k", DataType = 7, Dims = { 1 }, Int64Data = { 2 } });
        graph.Node.Add(Op("TopK", ["data", "k"], "values", "indices"));
        graph.Node.Add(Op("Neg", ["values"], "result"));
        graph.Output.Add(Tensor("indices", 7, 2, 2));
        graph.Output.Add(Tensor("result", 1, 2, 2));
        var graph2 = Compare(model, [Input<float>("data", [-5, -2, 0, 3, 4, .25f, -.75f, 9.5f, 10.5f, 11], 2, 5)]);
        var rank = Assert.Single(graph2.Node, n => n.OpType == "TopK");
        Assert.Equal(new[] { "values", "indices" }, rank.Output.ToArray());
    }

    [Fact]
    public void MissingSequenceOutputDoesNotSwapTheHiddenAndCellStates()
    {
        var model = Model("states");
        var graph = model.Graph;
        graph.Input.Add(Tensor("data", 1, 3, 1, 1));
        graph.Initializer.Add(new TensorProto { Name = "w", DataType = 1, Dims = { 1, 4, 1 },
            FloatData = { 1f, 2f, .5f, .25f } });
        graph.Initializer.Add(new TensorProto { Name = "r", DataType = 1, Dims = { 1, 4, 1 },
            FloatData = { -.25f, -.5f, .25f, 1f } });
        var op = Op("LSTM", ["data", "w", "r"], "", "h", "c");
        op.Attribute.Add(new AttributeProto { Name = "hidden_size", Type = Type.Int, I = 1 });
        graph.Node.Add(op);
        graph.Output.Add(Tensor("c", 1, 1, 1, 1));
        graph.Output.Add(Tensor("h", 1, 1, 1, 1));
        var graph2 = Compare(model, [Input<float>("data", [1f, .5f, 2f], 3, 1, 1)]);
        Assert.Single(graph2.Node, n => n.OpType == "LSTM");
    }

    private static GraphProto Compare(ModelProto model, NamedOnnxValue[] feeds)
    {
        byte[] source = model.ToByteArray();
        var admission = new ExecutionAdmission(source, Budget, Budget, default, prepareDirectMl: true);
        admission.Verify(feeds, default);
        byte[] program = Assert.IsType<byte[]>(admission.CommonModel);
        var graph = ModelProto.Parser.ParseFrom(program).Graph;
        Assert.Equal(model.Graph.Output.Select(port => port.Name), graph.Output.Select(port => port.Name));
        using var options = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
        using var original = new InferenceSession(source, options);
        using var reference = original.Run(feeds);
        using var compiled = new InferenceSession(program, options);
        using var actual = compiled.Run(feeds);
        foreach (var item in reference)
        {
            var value = actual.Single(x => x.Name == item.Name);
            int type = graph.Output.Single(o => o.Name == item.Name).Type.TensorType.ElemType;
            if (type == 2)
                Assert.Equal(item.AsTensor<byte>().ToArray(), value.AsTensor<byte>().ToArray());
            else if (type == 7)
                Assert.Equal(item.AsTensor<long>().ToArray(), value.AsTensor<long>().ToArray());
            else
                Assert.Equal(item.AsTensor<float>().ToArray(), value.AsTensor<float>().ToArray());
        }
        return graph;
    }
}
