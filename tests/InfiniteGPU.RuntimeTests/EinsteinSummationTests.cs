using System.Runtime.InteropServices;
using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Onnx;
using Xunit;
using AttributeKind = Onnx.AttributeProto.Types.AttributeType;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class EinsteinSummationTests
{
    [Theory]
    [InlineData("ij,jk->ik")]
    [InlineData(" ij, jk ")]
    [InlineData("Ia,aB->IB")]
    public void OnnxAndAtenUseTheSameProjection(string expression)
    {
        var node = Source(expression, 2);
        Assert.Null(OnnxOperations.Normalize(node, 11, 2));
        var onnx = Assert.IsType<EinsteinSum>(OnnxOperations.Normalize(node, 12, 2));
        TensorSpec[] inputs = [new(ScalarType.Float32, [2, 3]), new(ScalarType.Float32, [3, 2])];
        var aten = AtenOperations.Bind(AtenOperations.Resolve("einsum", "")!, inputs,
            new(new AtenText("equation", expression)));
        Assert.Equal(onnx, aten);
        var graph = new Region(inputs, [new(onnx, [0, 1])], [2], 4096);
        Assert.Equal(new long[] { 2, 2 }, graph.Values[2].Dimensions.ToArray());
        Assert.Equal(24, RegionWork.Estimate(graph));
        byte[][] data = [Bytes(1, 2, 3, 4, 5, 6), Bytes(0, -1, 2, 1, 1, 0)];
        Assert.Equal(new float[] { 7, 1, 16, 1 }, Execute(graph, data));
    }

    [Fact]
    public void DiagonalsScalarsRepeatedAxesAndThreeOperandsAreExecutable()
    {
        var square = new TensorSpec(ScalarType.Float32, [3, 3]);
        var trace = new Region([square], [new(new EinsteinSum("ii->"), [0])], [1], 4096);
        Assert.Empty(trace.Values[1].Dimensions);
        Assert.Equal(new[] { 15f }, Execute(trace, [Bytes(1, 2, 3, 4, 5, 6, 7, 8, 9)]));
        var mixed = new Region([square, new(ScalarType.Float32, [3]), new(ScalarType.Float32, [])],
            [new(new EinsteinSum("ii,i,->"), [0, 1, 2])], [3], 4096);
        Assert.Equal(new[] { 76f }, Execute(mixed, [Bytes(1, 2, 3, 4, 5, 6, 7, 8, 9), Bytes(1, 2, 3), Bytes(2)]));
        var implicitAxes = new EinsteinEquation("...a,Zb").Resolve([[3, 4], [2, 5]]);
        Assert.Equal(new long[] { 3, 2, 4, 5 }, implicitAxes.Dimensions);
    }

    [Fact]
    public void AdapterMakesThePyTorchEllipsisExplicitForOnnx()
    {
        long[][] dims = [[3, 2, 4], [2, 1, 4, 3]];
        var expression = new EinsteinEquation("...ij,...jk->ik");
        Assert.Throws<InvalidDataException>(() => expression.Resolve(dims));
        var expanded = expression.Resolve(dims, torch: true);
        Assert.Equal(new long[] { 2, 3 }, expanded.Dimensions);
        Assert.DoesNotContain("...", expanded.Canonical);
        Assert.Equal(expanded.Dimensions, new EinsteinEquation(expanded.Canonical).Resolve(dims).Dimensions);
        TensorSpec[] inputs = [new(ScalarType.Float32, dims[0]), new(ScalarType.Float32, dims[1])];
        var operation = AtenOperations.Bind(AtenOperations.Resolve("einsum", "")!, inputs,
            new(new AtenText("equation", expression.Expression)));
        var graph = new Region(inputs, [new(operation, [0, 1])], [2], 4096);
        Assert.Equal(Enumerable.Repeat(24f, 6).ToArray(),
            Execute(graph, [Bytes([.. Enumerable.Repeat(1f, 24)]), Bytes([.. Enumerable.Repeat(1f, 24)])]));
    }

    [Fact]
    public void IntermediateAndTensorBudgetsAreCheckedBeforeDispatch()
    {
        // The intermediate outer product has 65,536 values. The final result is a scalar.
        var vector = new TensorSpec(ScalarType.Float32, [256]);
        Region Build(long limit) => new([vector], [new(new EinsteinSum("i,j,i,j->"), [0, 0, 0, 0])], [1], limit);
        var graph = Build(4 << 20);
        Assert.True(graph.TensorBytes > 256 * 256 * sizeof(float));
        Assert.Throws<InvalidDataException>(() => Build(graph.TensorBytes - 1));
        Assert.Equal(graph.TensorBytes, Build(graph.TensorBytes).TensorBytes);
        var large = new TensorSpec(ScalarType.Float32, [65536]);
        Assert.Throws<InvalidDataException>(() => new Region([large],
            [new(new EinsteinSum("i,j,i,j->"), [0, 0, 0, 0])], [1], long.MaxValue));
    }

    [Theory]
    [InlineData("ij,jk->il")]
    [InlineData("ij,jk->iik")]
    [InlineData("ij,->...")]
    [InlineData("ij,jk->i->k")]
    [InlineData("i.i,jk->ik")]
    [InlineData("...i...,ij")]
    [InlineData("ij,ij\n")]
    [InlineData("Iλ,Jλ")]
    public void MalformedLabelSetsDoNotReachAnEngine(string expression) =>
        Assert.Null(OnnxOperations.Normalize(Source(expression, 2), 18, 2));

    [Fact]
    public void RanksScalarKindsAndContractionOrderAreValidated()
    {
        var schema = AtenOperations.Resolve("einsum", "")!;
        TensorSpec[] specs = [new(ScalarType.Float32, [1, 2]), new(ScalarType.Float32, [2, 3])];
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(new EinsteinSum("ii,jk"), specs));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(new EinsteinSum("i,j"), specs));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(new EinsteinSum("ij,jk"),
            [specs[0], new(ScalarType.Int64, [2, 3])]));
        Assert.Throws<NotSupportedException>(() => AtenOperations.Bind(schema, specs,
            new(new AtenText("equation", "ij,jk"), new AtenIntegers("path", [0, 0]))));
        Assert.Throws<NotSupportedException>(() => AtenOperations.Bind(schema, [specs[0]], new(new AtenText("equation", "ij->ji"))));
        Assert.Null(OnnxOperations.Normalize(Source("ij,jk", 1), 18, 2));
        var malformed = Source("ij,jk", 2);
        malformed.Attribute.Add(malformed.Attribute[0].Clone());
        Assert.Null(OnnxOperations.Normalize(malformed, 18, 2));
    }

    private static float[] Execute(Region graph, byte[][] data)
    {
        var cpu = new RegionRuntime([OrtRegionBackend.Cpu(1)]);
        return MemoryMarshal.Cast<byte, float>(Assert.Single(cpu.Execute(graph, data, default, default).Tensors)).ToArray();
    }

    private static NodeProto Source(string expression, int count) => new()
    {
        OpType = "Einsum", Input = { Enumerable.Range(0, count).Select(i => "t" + i) }, Output = { "result" },
        Attribute = { new AttributeProto { Name = "equation", Type = AttributeKind.String, S = ByteString.CopyFromUtf8(expression) } }
    };

    private static byte[] Bytes(params float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
}
