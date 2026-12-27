using Google.Protobuf;
using InfiniteGPU.Desktop.Services.Inference;
using InfiniteGPU.Desktop.Services.Partitioning;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed class IterationShapeTests
{
    private static AttributeProto Body(GraphProto graph, string name = "body") =>
        new() { Type = AttributeProto.Types.AttributeType.Graph, Name = name, G = graph };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ScanEightKeepsWholeSequencesWhenRowsSplitUnevenly(bool explicitLengths)
    {
        var model = Model();
        model.IrVersion = 4;
        model.OpsetImport[0].Version = 8;
        var graph = model.Graph;
        if (explicitLengths) graph.Input.Add(Tensor("lengths", 7, "batch"));
        graph.Input.Add(Tensor("init", 1, "batch", 2));
        graph.Input.Add(Tensor("x", 1, "batch", 3, 2));
        var scan = Op("Scan", [explicitLengths ? "lengths" : "", "init", "x"], "last", "history");
        scan.Attribute.Add(new AttributeProto { Name = "num_scan_inputs", I = 1, Type = AttributeProto.Types.AttributeType.Int });
        scan.Attribute.Add(Body(new GraphProto
        {
            Name = "sum", Input = { Tensor("prior", 1, 2), Tensor("sample", 1, 2) },
            Node = { Op("Add", ["prior", "sample"], "current"), Op("Identity", ["current"], "seen") },
            Output = { Tensor("current", 1, 2), Tensor("seen", 1, 2) }
        }));
        graph.Node.Add(scan);
        graph.Node.Add(Op("Abs", ["history"], "out"));
        graph.Output.Add(Tensor("last", 1, "batch", 2));
        graph.Output.Add(Tensor("out", 1, "batch", 3, 2));
        byte[] source = model.ToByteArray();
        var data = new List<NamedOnnxValue>();
        if (explicitLengths) data.Add(Input("lengths", new long[] { 1, 3, 2 }, 3));
        data.Add(Input("init", new float[] { 1, 2, 1, 2, 1, 2 }, 3, 2));
        data.Add(Input("x", Enumerable.Range(1, 18).Select(n => (float)n).ToArray(), 3, 3, 2));
        var full = Inference.Run(source, data);
        Assert.Equal(explicitLengths ? new float[] { 2, 4, 28, 32, 29, 32 } :
            new float[] { 10, 14, 28, 32, 46, 50 }, full["last"].AsTensor<float>().ToArray());
        var stages = Compiler.Compile(source, data.ToArray(), 1 << 20, 2, microBatchCount: 2);
        Assert.Equal(2, stages.Count);
        var parts = Enumerable.Range(0, 2).Select(i =>
            Inference.Compare(source, stages, InferenceTensors.Slice(data.ToArray(), i, 2).ToArray())).ToArray();
        foreach (var (name, tensor) in full)
            Assert.Equal(tensor.AsTensor<float>().ToArray(), parts.SelectMany(p => p[name].AsTensor<float>()).ToArray());
        if (!explicitLengths) return;
        data[0] = Input("lengths", new long[] { 1, 4, 2 }, 3);
        var entry = new ExecutionAdmission(source, 1 << 20, 1024, default);
        Assert.Throws<NotSupportedException>(() => entry.Verify(data, default));
    }

    [Fact]
    public void ACounterOnlyProvesASliceInsideEveryTripAndInsideTheSameLoop()
    {
        var start = new TensorLayout(7, [1]) { Counter = new IterationIndex(5) };
        var right = ShapeInference.Output(Op("Add", ["i", "one"], "end"), [start, new(7, [], [1])], 0, null);
        var slice = Op("Slice", ["data", "start", "end"], "part");
        var result = ShapeInference.Output(slice, [new(7, [5], [7, 11, 13, 17, 19]), start, right], 0, null);
        Assert.Equal([1L], result.Dimensions);
        Assert.Null(result.Integers);
        Assert.Throws<NotSupportedException>(() => ShapeInference.Output(slice, [new(7, [4]), start, right], 0, null));
        var nested = start with { Counter = new IterationIndex(5) };
        Assert.Throws<NotSupportedException>(() => ShapeInference.Output(slice, [new(7, [5]), nested, right], 0, null));
    }

    [Fact]
    public void NormalizingARangeBoundDoesNotChangeTheOtherConsumersOfTheBranch()
    {
        var model = Model();
        var graph = model.Graph;
        graph.Input.Add(Tensor("data", 1, 2, 2));
        foreach (var (name, number) in new[] { ("zero", 0), ("one", 1), ("four", 4) })
        {
            var literal = Op("Constant", [], name);
            literal.Attribute.Add(new AttributeProto { Name = "value_int", Type = AttributeProto.Types.AttributeType.Int, I = number });
            graph.Node.Add(literal);
        }
        var vector = Op("Constant", [], "vector");
        vector.Attribute.Add(new AttributeProto { Name = "value_ints", Type = AttributeProto.Types.AttributeType.Ints, Ints = { 4 } });
        graph.Node.Add(vector);
        graph.Node.Add(Op("Size", ["data"], "size"));
        graph.Node.Add(Op("Equal", ["size", "four"], "matches"));
        var select = Op("If", ["matches"], "bound");
        foreach (bool positive in new[] { true, false })
            select.Attribute.Add(Body(new GraphProto
            {
                Name = positive ? "pos" : "neg",
                Node = { Op("Identity", [positive ? "vector" : "one"], "result") },
                Output = { new ValueInfoProto { Name = "result" } }
            }, positive ? "then_branch" : "else_branch"));
        graph.Node.Add(select);
        graph.Node.Add(Op("Range", ["zero", "bound", "one"], "values"));
        graph.Node.Add(Op("Identity", ["bound"], "copy"));
        graph.Output.Add(Tensor("values", 7, 4));
        graph.Output.Add(Tensor("copy", 7, 1));
        var admission = new ExecutionAdmission(model.ToByteArray(), 1 << 20, 1024, default);
        NamedOnnxValue[] data = [Input("data", new float[4], 2, 2)];
        admission.Verify(data, default);
        var results = Inference.Run(admission.Executable, data);
        admission.VerifyOutputs(results.Values.Select(v => InferenceTensors.Copy(v, 1024)).ToArray());
        Assert.Equal(new long[] { 0, 1, 2, 3 }, results["values"].AsTensor<long>().ToArray());
        Assert.Equal(new[] { 1 }, results["copy"].AsTensor<long>().Dimensions.ToArray());
        Assert.Equal(4L, results["copy"].AsTensor<long>().Single());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OnlyFixedPortDeclarationsCanSpecializeShapeConditions(bool fixedShape)
    {
        var model = Model();
        var graph = model.Graph;
        graph.Input.Add(Tensor("x", 1, fixedShape ? (object)2 : "batch", 2));
        graph.Node.Add(Op("Size", ["x"], "size"));
        var four = Op("Constant", [], "four");
        four.Attribute.Add(new AttributeProto { Name = "value_int", Type = AttributeProto.Types.AttributeType.Int, I = 4 });
        graph.Node.Add(four);
        graph.Node.Add(Op("Equal", ["size", "four"], "predicate"));
        var choose = Op("If", ["predicate"], "__ig_branch_0");
        foreach (bool positive in new[] { true, false })
            choose.Attribute.Add(Body(new GraphProto
            {
                Name = positive ? "pos" : "neg",
                Node = { Op("Abs", ["x"], "local"), Op(positive ? "Identity" : "Neg", ["local"], "result") },
                Output = { new ValueInfoProto { Name = "result" } }
            }, positive ? "then_branch" : "else_branch"));
        graph.Node.Add(choose);
        graph.Output.Add(Tensor("__ig_branch_0", 1, "batch", 2));
        var original = model.ToByteArray();
        var admission = new ExecutionAdmission(original, 1 << 20, 1024, default);
        Assert.Equal(!fixedShape, ModelProto.Parser.ParseFrom(admission.Executable).Graph.Node.Any(n => n.OpType == "If"));
        foreach (int rows in fixedShape ? new[] { 2 } : new[] { 2, 3, 1 })
        {
            NamedOnnxValue[] data = [Input("x", Enumerable.Repeat(-1f, 2 * rows).ToArray(), rows, 2)];
            admission.Verify(data, default);
            var expected = Inference.Run(original, data)["__ig_branch_0"];
            var actual = Inference.Run(admission.Executable, data)["__ig_branch_0"];
            admission.VerifyOutputs([InferenceTensors.Copy(actual, 1024)]);
            Assert.Equal(expected.AsTensor<float>().ToArray(), actual.AsTensor<float>().ToArray());
            Assert.All(actual.AsTensor<float>(), n => Assert.Equal(rows == 2 ? 1f : -1f, n));
        }
    }
}
