using Google.Protobuf;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;
using static InfiniteGPU.PartitionTests.RecurrentRowTests;

namespace InfiniteGPU.PartitionTests;

public sealed class RecurrentStopTests
{
    internal static ModelProto Decoder(int trips = 7)
    {
        var model = Model("independent_stops");
        var graph = model.Graph;
        graph.Input.Add(Tensor("limit", 7, "batch"));
        graph.Initializer.Add(Integers("count", [], trips));
        graph.Initializer.Add(Integers("no", [], 0));
        graph.Initializer.Add(Integers("axis", [1], 1));
        graph.Initializer.Add(Integers("pad", [], -1));
        graph.Initializer.Add(Integers("blank", [1, trips], Enumerable.Repeat(-1L, trips).ToArray()));
        graph.Initializer.Add(Integers("position", [trips], Enumerable.Range(0, trips).Select(i => (long)i).ToArray()));
        graph.Node.Add(Op("Sub", ["limit", "limit"], "zero"));
        graph.Node.Add(Op("Equal", ["zero", "pad"], "waiting"));
        graph.Node.Add(Op("Unsqueeze", ["zero", "axis"], "column"));
        graph.Node.Add(Op("Add", ["column", "blank"], "empty"));
        var reduce = Op("ReduceMin", ["flag"], "all");
        reduce.Attribute.Add(new AttributeProto { Name = "keepdims", Type = AttributeProto.Types.AttributeType.Int, I = 0 });
        var body = new GraphProto
        {
            Name = "step",
            Input = { Tensor("i", 7), Tensor("condition", 9), Tensor("tokens", 7, "batch", trips),
                Tensor("length", 7, "batch"), Tensor("done", 9, "batch") },
            Output = { Tensor("continue", 9), Tensor("updated", 7, "batch", trips),
                Tensor("size", 7, "batch"), Tensor("finished", 9, "batch") },
            Node = {
                Op("Where", ["done", "pad", "i"], "choice"),
                Op("Unsqueeze", ["choice", "axis"], "picked"),
                Op("Equal", ["position", "i"], "where"),
                Op("Where", ["where", "picked", "tokens"], "updated"),
                Op("Not", ["done"], "alive"),
                CastLong("alive", "increment"),
                Op("Add", ["length", "increment"], "size"),
                Op("Equal", ["size", "limit"], "reached"),
                Op("Or", ["done", "reached"], "finished"),
                CastLong("finished", "flag"), reduce, Op("Equal", ["all", "no"], "continue")
            }
        };
        graph.Node.Add(Recurrence("Loop", ["count", "", "empty", "zero", "waiting"],
            ["ids", "lengths", "flags"], body));
        graph.Output.Add(Tensor("ids", 7, "batch", trips));
        graph.Output.Add(Tensor("lengths", 7, "batch"));
        return model;

        static NodeProto CastLong(string input, string output)
        {
            var node = Op("Cast", [input], output);
            node.Attribute.Add(new AttributeProto { Name = "to", Type = AttributeProto.Types.AttributeType.Int, I = 7 });
            return node;
        }
    }

    private static void ExpandInitialState(GraphProto graph, string value)
    {
        graph.Node[0] = Op("Expand", [value, "shape"], "zero");
        graph.Node.Insert(0, Op("Shape", ["limit"], "shape"));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void RowsFinishingOnDifferentIterationsPreserveTokensLengthsAndPadding(bool expand, bool fixedLength)
    {
        var source = Decoder();
        if (expand) ExpandInitialState(source.Graph, "no");
        if (fixedLength)
            source.Graph.Node[^1].Attribute[0].G.Node[8] = Op("Identity", ["done"], "finished");
        var model = source.ToByteArray();
        long[] stops = [1, 3, 2, 6, 9];
        NamedOnnxValue[] Feed(int offset, int rows) => [Input("limit", stops[offset..(offset + rows)], rows)];
        var stages = Compiler.Compile(model, Feed(0, 5), 1 << 20, 2, microBatchCount: 3);
        var actual = Ranges().Select(r => Inference.Compare(model, stages, Feed(r.Offset, r.Count))).ToArray();
        var expected = Inference.Run(model, Feed(0, 5));
        Assert.Equal(fixedLength ? [7L, 7, 7, 7, 7] : new long[] { 1, 3, 2, 6, 7 }, expected["lengths"].AsTensor<long>().ToArray());
        foreach (var name in expected.Keys)
            Assert.Equal(expected[name].AsTensor<long>().ToArray(),
                actual.SelectMany(part => part[name].AsTensor<long>()).ToArray());
    }

    [Theory]
    [InlineData("padding")]
    [InlineData("preexisting-token")]
    [InlineData("nonzero-fill")]
    [InlineData("mask")]
    [InlineData("cross-row-stop")]
    [InlineData("flag-leak")]
    [InlineData("counter")]
    [InlineData("finished")]
    public void CollectiveStopRequiresFrozenFinishedRows(string fault)
    {
        var model = Decoder();
        var graph = model.Graph;
        var body = graph.Node[^1].Attribute[0].G;
        switch (fault)
        {
            case "padding": body.Node[0].Input[1] = "no"; break;
            case "preexisting-token": graph.Initializer.Single(w => w.Name == "blank").Int64Data[5] = 2; break;
            case "nonzero-fill": ExpandInitialState(graph, "pad"); break;
            case "mask": graph.Initializer.Single(w => w.Name == "position").Int64Data[0] = 3; break;
            case "cross-row-stop": body.Node[^2].OpType = "ReduceMax"; break;
            case "flag-leak": body.Node.Add(Op("Identity", ["continue"], "leaked")); break;
            case "counter": body.Node[5].Input[0] = "done"; break;
            case "finished": body.Node[8].OpType = "Xor"; break;
        }
        var source = model.ToByteArray();
        var feed = new[] { Input("limit", new long[] { 1, 4, 2, 8, 3 }, 5) };
        _ = Compiler.Compile(source, feed, 1 << 20, 1);
        Assert.Throws<NotSupportedException>(() => Compiler.Compile(source, feed, 1 << 20, 1, microBatchCount: 3));
    }
}
