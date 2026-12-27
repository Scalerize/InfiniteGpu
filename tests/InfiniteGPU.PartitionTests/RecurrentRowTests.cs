using Google.Protobuf;
using InfiniteGPU.Desktop.Services;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed class RecurrentRowTests
{
    internal static TensorProto Integers(string name, long[] dimensions, params long[] values) =>
        new() { Name = name, DataType = 7, Dims = { dimensions }, Int64Data = { values } };

    private static AttributeProto Axes(string name, params long[] axes) =>
        new() { Name = name, Type = AttributeProto.Types.AttributeType.Ints, Ints = { axes } };

    internal static NodeProto Recurrence(string kind, string[] inputs, string[] outputs, GraphProto body)
    {
        var node = Op(kind, inputs, outputs);
        node.Attribute.Add(new AttributeProto { Name = "body", Type = AttributeProto.Types.AttributeType.Graph, G = body });
        return node;
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(7)]
    public void CountedLoopCarriesTheSameRowsAcrossEveryStep(int iterations)
    {
        var model = Counter(iterations);
        var source = model.ToByteArray();
        var values = Enumerable.Range(-4, 10).Select(n => (float)n).ToArray();
        var stages = Compiler.Compile(source, [Input("x", values, 5, 2)], 1 << 20, 2, microBatchCount: 3);
        Assert.Equal(2, stages.Count);
        Assert.Contains("inc", stages[1].InputNames);
        var samples = new List<float>();
        foreach ((int start, int count) in Ranges())
        {
            var feeds = new[] { Input("x", values[(2 * start)..(2 * (start + count))], count, 2) };
            var result = Inference.Compare(source, stages, feeds);
            samples.AddRange(result["result"].AsTensor<float>());
        }
        Assert.Equal(values.Select(v => v + Math.Max(0, v) * iterations), samples);
    }

    internal static ModelProto Counter(int steps)
    {
        var model = Model("counter");
        var graph = model.Graph;
        graph.Input.Add(Tensor("x", 1, "batch", 2));
        graph.Initializer.Add(Integers("steps", [], steps));
        graph.Node.Add(Op("Relu", ["x"], "inc"));
        graph.Node.Add(Recurrence("Loop", ["steps", "", "x"], ["result"], new GraphProto
        {
            Name = "increment",
            Input = { Tensor("i", 7), Tensor("condition", 9), Tensor("state", 1, "batch", 2) },
            Output = { Tensor("continue", 9), Tensor("next", 1, "batch", 2) },
            Node = { Op("Identity", ["condition"], "continue"), Op("Add", ["state", "inc"], "next") }
        }));
        graph.Output.Add(Tensor("result", 1, "batch", 2));
        return model;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ScanPreservesEachTimeSeriesInBothDirections(bool reverse)
    {
        var model = Model("scan");
        var graph = model.Graph;
        graph.Input.Add(Tensor("x", 1, "batch", 3, 2));
        graph.Input.Add(Tensor("seed", 1, "batch", 2));
        graph.Node.Add(Op("Relu", ["x"], "data"));
        var scan = Recurrence("Scan", ["seed", "data"], ["result", "history"], new GraphProto
        {
            Name = "scan_step",
            Input = { Tensor("state", 1, "batch", 2), Tensor("row", 1, "batch", 2) },
            Output = { Tensor("next", 1, "batch", 2), Tensor("out", 1, "batch", 2) },
            Node = { Op("Add", ["state", "row"], "next"), Op("Identity", ["next"], "out") }
        });
        scan.Attribute.Add(new AttributeProto { Name = "num_scan_inputs", Type = AttributeProto.Types.AttributeType.Int, I = 1 });
        scan.Attribute.Add(Axes("scan_input_axes", -2));
        scan.Attribute.Add(Axes("scan_output_axes", 1));
        scan.Attribute.Add(Axes("scan_input_directions", reverse ? 1 : 0));
        graph.Node.Add(scan);
        graph.Output.Add(Tensor("result", 1, "batch", 2));
        graph.Output.Add(Tensor("history", 1, "batch", 3, 2));
        var source = model.ToByteArray();
        var data = Enumerable.Range(-4, 30).Select(n => (float)n).ToArray();
        NamedOnnxValue[] Feed(int i, int count) =>
        [
            Input("x", data[(6 * i)..(6 * (i + count))], count, 3, 2),
            Input("seed", new float[count * 2], count, 2)
        ];
        var stages = Compiler.Compile(source, Feed(0, 5), 1 << 20, 2, microBatchCount: 3);
        var expected = Inference.Run(source, Feed(0, 5));
        var actual = Ranges().Select(r => Inference.Compare(source, stages, Feed(r.Offset, r.Count))).ToArray();
        foreach (var name in expected.Keys)
            Assert.Equal(expected[name].AsTensor<float>().ToArray(),
                actual.SelectMany(part => part[name].AsTensor<float>()).ToArray());
    }

    [Fact]
    public void ScanCannotUseTheBatchItselfAsTime()
    {
        var model = Model("coupled_scan");
        var graph = model.Graph;
        graph.Input.Add(Tensor("x", 1, "batch", 2));
        graph.Initializer.Add(new TensorProto { Name = "seed", DataType = 1, Dims = { 2 }, FloatData = { 0, 0 } });
        var scan = Recurrence("Scan", ["seed", "x"], ["last", "sequence"], new GraphProto
        {
            Name = "step",
            Input = { Tensor("state", 1, 2), Tensor("point", 1, 2) },
            Output = { Tensor("next", 1, 2), Tensor("out", 1, 2) },
            Node = { Op("Add", ["state", "point"], "next"), Op("Identity", ["next"], "out") }
        });
        scan.Attribute.Add(new AttributeProto { Name = "num_scan_inputs", Type = AttributeProto.Types.AttributeType.Int, I = 1 });
        graph.Node.Add(scan);
        graph.Output.Add(Tensor("sequence", 1, "batch", 2));
        var source = model.ToByteArray();
        var feeds = new[] { Input("x", new float[10], 5, 2) };
        _ = Compiler.Compile(source, feeds, 1 << 20, 1);
        Assert.Throws<NotSupportedException>(() => Compiler.Compile(source, feeds, 1 << 20, 1, microBatchCount: 2));
    }

    [Fact]
    public void ABodyCannotReadAnotherSamplesRowThroughACapture()
    {
        var graph = Counter(3);
        var body = graph.Graph.Node[^1].Attribute[0].G;
        graph.Graph.Initializer.Add(Integers("index", [], 0));
        body.Node.Insert(1, Op("Gather", ["inc", "index"], "first"));
        body.Node[^1].Input[1] = "first";
        var source = graph.ToByteArray();
        var feeds = new[] { Input("x", new float[10], 5, 2) };
        _ = Compiler.Compile(source, feeds, 1 << 20, 1);
        Assert.Throws<NotSupportedException>(() => Compiler.Compile(source, feeds, 1 << 20, 1, microBatchCount: 2));
    }

    [Theory]
    [InlineData("count")]
    [InlineData("condition")]
    [InlineData("body")]
    public void FoldedShapeCannotDriveIterationControls(string mode)
    {
        var model = Counter(3);
        var graph = model.Graph;
        var loop = graph.Node[^1];
        var branch = mode == "body" ? loop.Attribute[0].G : graph;
        var argument = mode == "body" ? "state" : "x";
        branch.Initializer.Add(Integers("feature", [], 1));
        branch.Initializer.Add(Integers("two", [], 2));
        branch.Node.Insert(0, Op("Shape", [argument], "dimensions"));
        branch.Node.Insert(1, Op("Gather", ["dimensions", "feature"], "width"));
        if (mode == "count") loop.Input[0] = "width";
        else if (mode == "condition")
        {
            branch.Node.Insert(2, Op("Equal", ["width", "two"], "enable"));
            loop.Input[1] = "enable";
        }
        else branch.Node[2] = Op("Equal", ["width", "two"], "continue");
        var source = model.ToByteArray();
        var feeds = new[] { Input("x", new float[10], 5, 2) };
        Assert.Single(Compiler.Compile(source, feeds, 1 << 20, 1));
        Assert.Throws<NotSupportedException>(() => Compiler.Compile(source, feeds, 1 << 20, 1, microBatchCount: 2));
    }

    internal static (int Offset, int Count)[] Ranges() => [(0, 1), (1, 2), (3, 2)];
}
