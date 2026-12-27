using Google.Protobuf;
using InfiniteGPU.Desktop.Services.Partitioning;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed class LoopTests
{
    private static ModelProto Recurrent(int count = 3)
    {
        var model = Model("counter");
        var graph = model.Graph;
        graph.Input.Add(Tensor("x", 1, 2));
        graph.Initializer.Add(new TensorProto { Name = "count", DataType = 7, Int64Data = { count } });
        graph.Node.Add(Op("Relu", ["x"], "delta"));
        var body = new GraphProto
        {
            Name = "step",
            Input = { Tensor("i", 7), Tensor("condition", 9), Tensor("state", 1, 2) },
            Output = { Tensor("keep", 9), Tensor("next", 1, 2) },
            Node = { Op("Identity", ["condition"], "keep"), Op("Add", ["state", "delta"], "next") }
        };
        var loop = Op("Loop", ["count", "", "x"], "result");
        loop.Attribute.Add(new AttributeProto { Name = "body", Type = AttributeProto.Types.AttributeType.Graph, G = body });
        graph.Node.Add(loop);
        graph.Output.Add(Tensor("result", 1, 2));
        return model;
    }

    [Fact]
    public void CountedLoopTransfersItsCapturedValueAndKeepsStateLocal()
    {
        var model = Recurrent().ToByteArray();
        var feeds = new[] { Input("x", new[] { -3f, 4f }, 2) };
        var stages = Compiler.Compile(model, feeds, 1 << 20, 2);
        Assert.Contains("delta", stages[1].InputNames);
        var actual = Inference.Compare(model, stages, feeds);
        Assert.Equal(new[] { -3f, 16f }, actual["result"].AsTensor<float>().ToArray());
    }

    [Fact]
    public void ScanAccumulatesAcrossATypedSequence()
    {
        var model = Model("series");
        var graph = model.Graph;
        graph.Input.Add(Tensor("x", 1, 3, 2));
        graph.Input.Add(Tensor("init", 1, 2));
        graph.Node.Add(Op("Relu", ["x"], "positive"));
        var body = new GraphProto
        {
            Name = "step", Input = { Tensor("state", 1, 2), Tensor("entry", 1, 2) },
            Output = { Tensor("sum", 1, 2), Tensor("value", 1, 2) },
            Node = { Op("Add", ["state", "entry"], "sum"), Op("Identity", ["sum"], "value") }
        };
        var scan = Op("Scan", ["init", "positive"], "end", "all");
        scan.Attribute.Add(new AttributeProto { Name = "body", Type = AttributeProto.Types.AttributeType.Graph, G = body });
        scan.Attribute.Add(new AttributeProto { Name = "num_scan_inputs", Type = AttributeProto.Types.AttributeType.Int, I = 1 });
        graph.Node.Add(scan);
        graph.Output.Add(Tensor("end", 1, 2));
        graph.Output.Add(Tensor("all", 1, 3, 2));
        var feeds = new[] { Input("x", new[] { 1f, 2f, 3f, 4f, -5f, 6f }, 3, 2), Input("init", new float[2], 2) };
        var bytes = model.ToByteArray();
        var actual = Inference.Compare(bytes, Compiler.Compile(bytes, feeds, 1 << 20, 2), feeds);
        Assert.Equal(new[] { 1f, 2f, 4f, 6f, 4f, 12f }, actual["all"].AsTensor<float>().ToArray());
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(4097)]
    public void RejectsUnboundedOrOversizedIteration(int count)
    {
        var admission = new ExecutionAdmission(Recurrent(count).ToByteArray(), 1 << 20, 1 << 16, default);
        Assert.Throws<NotSupportedException>(() => admission.Verify([Input("x", new float[2], 2)], default));
    }
}
