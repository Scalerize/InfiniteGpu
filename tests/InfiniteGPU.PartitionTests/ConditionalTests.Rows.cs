using Google.Protobuf;
using InfiniteGPU.Desktop.Services.Inference;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed partial class ConditionalTests
{
    [Theory]
    [InlineData("batch")]
    [InlineData("frames")]
    [InlineData("records")]
    public void SharedNestedControlKeepsWholeRowsAcrossAnUnevenSplit(string axis)
    {
        var model = Conditional(axis);
        var g = model.Graph;
        g.Node.Insert(0, Op("Not", ["choose"], "switch"));
        g.Node[2].Input[0] = "switch";
        byte[] source = model.ToByteArray();
        var feeds = Inputs(false, true);
        var plan = Compiler.CompileSource(source, feeds, 1 << 20, null, 3, default, 3, null, null,
            canReplicateInputs: true).ToArray();
        Assert.Equal(3, plan.Length);
        Assert.Equal(["x"], Assert.IsType<string[]>(plan[0].SliceInputNames));
        foreach (bool choose in new[] { true, false })
        foreach (bool nested in new[] { true, false })
        {
            feeds = Inputs(choose, nested);
            var expected = Inference.Run(source, feeds)["output"].AsTensor<float>().ToArray();
            var joined = new List<float>();
            for (int i = 0; i < 3; ++i)
            {
                var chunk = InferenceTensors.Slice(feeds, i, 3, plan[0].SliceInputNames).ToArray();
                var result = Inference.Compare(source, plan, chunk);
                joined.AddRange(result["output"].AsTensor<float>());
            }
            Assert.Equal(expected, joined);
        }
        Assert.Throws<NotSupportedException>(() =>
            Compiler.CompileSource(source, feeds, 1 << 20, null, 2, default, 3, null, null).ToArray());
    }

    [Theory]
    [InlineData("data")]
    [InlineData("shape")]
    [InlineData("nested")]
    [InlineData("aggregate")]
    [InlineData("random")]
    public void ASharedBooleanCannotHideAForbiddenDependency(string reason)
    {
        var model = Conditional("rows");
        var g = model.Graph;
        var gate = g.Node[1];
        var inner = gate.Attribute[0].G.Node.Single();
        var branch = gate.Attribute[1].G;
        var feeds = Inputs(true, true);
        switch (reason)
        {
            case "aggregate":
                var reduce = Op("ReduceMean", ["residual"], "mean");
                reduce.Attribute.Add(new AttributeProto { Name = "axes", Type = AttributeProto.Types.AttributeType.Ints,
                    Ints = { 0 } });
                branch.Node.Insert(0, reduce);
                branch.Node[1].Input[1] = "mean";
                break;
            case "random":
                branch.Node[0] = Op("Dropout", ["residual"], "otherwise");
                break;
            case "data":
                var average = Op("ReduceMean", ["residual"], "scalar");
                average.Attribute.Add(new AttributeProto { Name = "keepdims", Type = AttributeProto.Types.AttributeType.Int, I = 0 });
                g.Initializer.Add(new TensorProto { Name = "zero", DataType = 1, FloatData = { 0 } });
                g.Node.Insert(1, average);
                g.Node.Insert(2, Op("Greater", ["scalar", "zero"], "toggle"));
                gate.Input[0] = "toggle";
                break;
            default:
                // Shape(x)[1] has a constant numerical value, but it is still
                // derived from x and cannot serve as a shared control source.
                g.Initializer.Add(RecurrentRowTests.Integers("feature", [], 1));
                g.Initializer.Add(RecurrentRowTests.Integers("four", [], 4));
                g.Node.Insert(0, Op("Shape", ["x"], "sizes"));
                g.Node.Insert(1, Op("Gather", ["sizes", "feature"], "width"));
                g.Node.Insert(2, Op("Equal", ["width", "four"], "toggle"));
                (reason == "nested" ? inner : gate).Input[0] = "toggle";
                break;
        }
        var source = model.ToByteArray();
        Assert.Single(Compiler.Compile(source, feeds, 1 << 20, 1));
        using var rejected = Compiler.CompileSource(source, feeds, 1 << 20, null, 2, default, 3,
            null, null, canReplicateInputs: true).GetEnumerator();
        Assert.Throws<NotSupportedException>(() => rejected.MoveNext());
    }

    private static NamedOnnxValue[] Inputs(bool choose, bool nested) =>
    [
        Input("x", Enumerable.Range(0, 28).Select(n => (float)(n - 9)).ToArray(), 7, 4),
        Input("choose", new[] { choose }), Input("nested", new[] { nested })
    ];
}
