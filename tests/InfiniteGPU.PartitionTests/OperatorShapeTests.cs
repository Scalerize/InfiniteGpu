using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Desktop.Services.Partitioning;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

/// <summary>Deliberately omit the internal value_info. The compiler must predict each ORT boundary.</summary>
public sealed partial class OperatorShapeTests
{
    private static AttributeProto Text(string name, string value) =>
        new() { Name = name, S = ByteString.CopyFromUtf8(value), Type = AttributeProto.Types.AttributeType.String };
    private static AttributeProto Number(string name, long value) =>
        new() { Name = name, I = value, Type = AttributeProto.Types.AttributeType.Int };
    private static AttributeProto Vector(string name, params long[] values) =>
        new() { Name = name, Ints = { values }, Type = AttributeProto.Types.AttributeType.Ints };
    private static NamedOnnxValue Data(string name, params int[] shape) =>
        Input(name, Enumerable.Range(0, shape.Aggregate(1, (a, b) => a * b))
            .Select(i => (i % 23 - 13) / 17f).ToArray(), shape);

    private static void Compare(NodeProto op, NamedOnnxValue[] data, int[] expected, int version = 17)
    {
        var model = Model(op.OpType);
        model.OpsetImport[0].Version = version;
        if (op.Domain.Length > 0) model.OpsetImport.Add(new OperatorSetIdProto { Domain = op.Domain, Version = 1 });
        var graph = model.Graph;
        foreach (var (name, value) in TensorLayout.ReadInputs(data))
            graph.Input.Add(Tensor(name, value.ElementType, value.Dimensions.Cast<object>().ToArray()));
        graph.Node.Add(op);
        graph.Node.Add(Op("Tanh", ["hidden"], "output"));
        graph.Output.Add(Tensor("output", 1, expected.Cast<object>().ToArray()));
        byte[] source = model.ToByteArray();
        var stages = Compiler.Compile(source, data, 1 << 20, 2);
        Assert.Equal(2, stages.Count);
        // A portable rewrite may split the arithmetic producing "hidden" across the two
        // stages. Check the inferred shape at the original port and the actual cut separately.
        var inferred = new OnnxGraph(model, TensorLayout.ReadInputs(data), new OnnxWeights(null), default);
        Assert.Equal(Array.ConvertAll(expected, static n => (long)n), inferred["hidden"].Layout.Dimensions);
        Assert.NotEmpty(stages[0].OutputNames);
        Assert.All(stages[0].OutputNames, name => Assert.Contains(name, stages[1].InputNames));
        var last = ModelProto.Parser.ParseFrom(stages[1].ModelBytes).Graph;
        var activation = Assert.Single(last.Node, node => node.Output.Contains("output"));
        Assert.Equal("hidden", Assert.Single(activation.Input));
        if (inferred.Nodes.Length == 2) Assert.Contains("hidden", stages[1].InputNames);
        else Assert.Single(stages.SelectMany(stage => ModelProto.Parser.ParseFrom(stage.ModelBytes).Graph.Node),
            node => node.Output.Contains("hidden"));
        var result = Inference.Compare(source, stages, data)["output"].AsTensor<float>();
        Assert.Equal(expected, result.Dimensions.ToArray());
    }

    [Theory]
    [InlineData("...ij,...jk->...ik")]
    [InlineData("...ij, ...jk")]
    public void ContractionsWithBatchBroadcast(string equation)
    {
        var op = Op("Einsum", ["x", "y"], "hidden");
        op.Attribute.Add(Text("equation", equation));
        Compare(op, [Data("x", 2, 1, 3, 5), Data("y", 1, 4, 5, 6)], [2, 4, 3, 6]);
    }

    [Fact]
    public void DiagonalReduction()
    {
        var op = Op("Einsum", ["x"], "hidden");
        op.Attribute.Add(Text("equation", "bii->b"));
        Compare(op, [Data("x", 4, 6, 6)], [4]);
    }

    [Theory]
    [InlineData("iij->i")]
    [InlineData("ijk->ii")]
    [InlineData("ijk->s")]
    [InlineData("...x...")]
    [InlineData("ijk,k")]
    public void InvalidEquationsNeverTrustTheDeclaredShape(string equation)
    {
        var op = Op("Einsum", ["x"], "hidden");
        op.Attribute.Add(Text("equation", equation));
        var call = new ShapeCall(new("", "Einsum", 17), op, [new TensorLayout(1, [1, 2, 3])]);
        Assert.Throws<InvalidOperationException>(() => OperatorShapes.Standard.Resolve(call.Key)(call, 0, new(1, [2])));
    }

    [Fact]
    public void ReverseSliceClampsSentinelEnds()
    {
        var op = Op("Slice", ["input", "starts", "ends", "axes", "steps"], "hidden");
        Compare(op, [Data("input", 3, 9), Input("starts", new[] { long.MaxValue }, 1),
            Input("ends", new[] { long.MinValue }, 1), Input("axes", new[] { -1L }, 1),
            Input("steps", new[] { -2L }, 1)], [3, 5]);
    }

    [Fact]
    public void TheSameConvolutionGeometryReconstructsTimeAndSpace()
    {
        var op = Op("ConvTranspose", ["x", "w"], "hidden");
        op.Attribute.Add(Vector("strides", 1, 2, 3));
        op.Attribute.Add(Vector("pads", 0, 1, 2, 1, 0, 1));
        op.Attribute.Add(Vector("output_padding", 0, 1, 1));
        op.Attribute.Add(Number("group", 2));
        Compare(op, [Data("x", 1, 4, 3, 4, 5), Data("w", 4, 3, 2, 3, 4)], [1, 6, 3, 9, 14]);
    }

    [Theory]
    [InlineData("SpaceToDepth", 2, 8, 6, 8, 4, 3)]
    [InlineData("DepthToSpace", 8, 4, 3, 2, 8, 6)]
    public void SubpixelPermutation(string name, int c, int h, int w, int oc, int oh, int ow)
    {
        var op = Op(name, ["x"], "hidden");
        op.Attribute.Add(Number("blocksize", 2));
        Compare(op, [Data("x", 2, c, h, w)], [2, oc, oh, ow]);
    }

    [Fact]
    public void CoordinateGridControlsOutputResolution() =>
        Compare(Op("GridSample", ["x", "grid"], "hidden"),
            [Data("x", 2, 3, 4, 5), Data("grid", 2, 7, 8, 2)], [2, 3, 7, 8]);

    [Theory]
    [InlineData("GRU", 3)]
    [InlineData("RNN", 1)]
    [InlineData("LSTM", 4)]
    public void RecurrentTimeAxisIsIndependentOfTheHiddenWidth(string name, int gates)
    {
        var op = Op(name, ["x", "w", "r"], "hidden");
        op.Attribute.Add(Text("direction", "bidirectional"));
        op.Attribute.Add(Number("hidden_size", 4));
        Compare(op, [Data("x", 5, 2, 3), Data("w", 2, gates * 4, 3), Data("r", 2, gates * 4, 4)],
            [5, 2, 2, 4]);
    }

    [Fact]
    public void WindowAndHopSetSpectrogramDimensions() =>
        Compare(Op("STFT", ["signal", "hop", "window"], "hidden"),
            [Data("signal", 2, 20, 1), Input("hop", new[] { 4L }), Data("window", 8)], [2, 4, 5, 2]);

    [Theory]
    [InlineData(17, 3, 7)]
    [InlineData(20, 4, 4)]
    public void FourierUsesTheImportedAxisConvention(int version, int first, int second)
    {
        var op = Op("DFT", ["x"], "hidden");
        op.Attribute.Add(Number("onesided", 1));
        Compare(op, [Data("x", 2, 4, 7, 1)], [2, first, second, 2], version);
    }

    [Fact]
    public void AnAdditionalRuleHasLocalScopeAndHonorsOpsetBoundaries()
    {
        var version = new OperatorKey("", "FutureOp", 4);
        var custom = new OperatorShapes([(version, (ShapeRule)Double)], OperatorShapes.Standard);
        var call = new ShapeCall(version, Op("FutureOp", ["x"], "y"), [new TensorLayout(1, [3, 10])]);
        Assert.Equal([3L, 20L], custom.Resolve(version with { Version = 6 })(call, 0, null).Dimensions);
        Assert.Throws<NotSupportedException>(() => custom.Resolve(version with { Version = 3 })(call, 0, null));
        Assert.Throws<NotSupportedException>(() => OperatorShapes.Standard.Resolve(version)(call, 0, null));
        Assert.Throws<ArgumentException>(() =>
            new OperatorShapes([(version, (ShapeRule)Double), (version, (ShapeRule)Double)]));

        static TensorLayout Double(in ShapeCall call, int index, TensorLayout? declaration) =>
            new(1, [3, call.Input(0).Dimensions[1] * 2]);
    }
}
