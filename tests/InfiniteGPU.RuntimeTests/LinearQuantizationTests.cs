using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using InfiniteGPU.Runtime.Delegation;
using Onnx;
using Xunit;
using AttributeKind = Onnx.AttributeProto.Types.AttributeType;

namespace InfiniteGPU.RuntimeTests;

public sealed class LinearQuantizationTests
{
    [Fact]
    public void AxisQuantizationPreservesTypesAcrossOnnxAndNumpyPorts()
    {
        var q = Source(true, true, Field("axis", -1));
        var dq = Source(false, true, Field("axis", 1));
        var encode = Assert.IsType<LinearQuantization>(OnnxOperations.Normalize(q, 13, 2));
        var decode = Assert.IsType<LinearQuantization>(OnnxOperations.Normalize(dq, 13, 2));
        TensorSpec[] inputs = [new(ScalarType.Float32, [2, 3]), new(ScalarType.Float32, [3]),
            new(ScalarType.Int8, [3])];
        RegionStep[] operations = [new(encode, [0, 1, 2]), new(decode, [3, 1, 2])];
        const int budget = 24 + 12 + 3 + 6 + 24;
        Assert.Throws<InvalidDataException>(() => new Runtime.TensorRegion(inputs, operations, [3, 4], budget - 1));
        var region = new Runtime.TensorRegion(inputs, operations, [3, 4], budget);
        Assert.Equal(ScalarType.Int8, region.Values[3].Type);
        Assert.True(region.Values[0].Matches(region.Values[4]));
        Assert.Equal(budget, region.TensorBytes);
        byte[][] data = [Bytes(.25f, 1.5f, -8.5f, 176, -256, 200), Bytes(.5f, 1, 1), [252, 3, 7]];
        RegionPackage.Validate(region, data, default);
        Assert.Contains("|i1", System.Text.Encoding.ASCII.GetString(RegionPackage.Header(region.Values[3])));
        var actual = Execute(region, data);
        Assert.Equal(new byte[] { 252, 5, 255, 127, 128, 127 }, actual[0]);
        Assert.Equal(Bytes(0, 2, -8, 65.5f, -131, 120), actual[1]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnOmittedZeroPointUsesTheDeclaredStorageOrDefaultsToUnsigned(bool signed)
    {
        var q = signed ? Source(true, false, Field("output_dtype", (long)ScalarType.Int8)) : Source(true, false);
        q.Input.Add("");
        var op = Assert.IsType<LinearQuantization>(OnnxOperations.Normalize(q, 21, 1));
        var type = signed ? ScalarType.Int8 : ScalarType.UInt8;
        var program = new Runtime.TensorRegion([new(ScalarType.Float32, [7]), new(ScalarType.Float32, [])],
            [new(op, [0, 1]), new(new LinearQuantization(false, false), [2, 1])], [2, 3], 512);
        Assert.Equal(type, program.Values[2].Type);
        Assert.Contains(signed ? "|i1" : "|u1", System.Text.Encoding.ASCII.GetString(RegionPackage.Header(program.Values[2])));
        var actual = Execute(program, [Bytes(-200, -1.25f, -.75f, .25f, .75f, 1.25f, 315), Bytes(.5f)]);
        Assert.Equal(signed ? new byte[] { 128, 254, 254, 0, 2, 2, 127 } : [0, 0, 0, 0, 2, 2, 255], actual[0]);
        Assert.Equal(signed ? Bytes(-64, -1, -1, 0, 1, 1, 63.5f) : Bytes(0, 0, 0, 0, 1, 1, 127.5f), actual[1]);
    }

    [Fact]
    public void EveryExecutionChecksAllScaleValuesBeforeStaging()
    {
        var op = new LinearQuantization(true, false, 1);
        var region = new Runtime.TensorRegion([new(ScalarType.Float32, [1, 2]), new(ScalarType.Float32, [2])],
            [new(op, [0, 1])], [2], 64);
        byte[][] inputs = [Bytes(-1, 2), Bytes(1, .5f)];
        RegionPackage.Validate(region, inputs, default);
        foreach (float invalid in new[] { 0f, -0f, -1, float.NaN, float.NegativeInfinity, float.PositiveInfinity,
                     float.Epsilon, float.MaxValue })
        {
            inputs[1] = Bytes(.25f, invalid);
            Assert.Throws<InvalidDataException>(() => RegionPackage.Validate(region, inputs, default));
            Assert.Throws<InvalidDataException>(() => region.ValidateIndexedInputs(inputs, default));
        }
        inputs[1] = Bytes(.25f, 1);
        Assert.Throws<OperationCanceledException>(() => region.ValidateIndexedInputs(inputs, new(true)));
        Assert.Throws<NotSupportedException>(() => new Runtime.TensorRegion(
            [region.Values[0], region.Values[1]], [new(new TensorOperation(OperationKind.Neg), [1]),
                new(op, [0, 2])], [3], 64));
    }

    [Fact]
    public void ARevisionCannotBorrowAnAttributeOrPrecisionFromAnotherSchema()
    {
        Assert.Null(OnnxOperations.Normalize(Source(true, false), 9, 2));
        Assert.Null(OnnxOperations.Normalize(Source(true, false, Field("axis", -1)), 10, 2));
        Assert.Null(OnnxOperations.Normalize(Source(false, false, Field("axis", 2)), 13, 2));
        Assert.Null(OnnxOperations.Normalize(Source(true, true, Field("block_size", 4)), 21, 2));
        Assert.Null(OnnxOperations.Normalize(Source(true, false, Field("output_dtype", 3)), 19, 2));
        Assert.Null(OnnxOperations.Normalize(Source(false, false, Field("output_dtype", 3)), 23, 2));
        Assert.Null(OnnxOperations.Normalize(Source(true, false, Field("precision", 10)), 23, 2));
        Assert.Null(OnnxOperations.Normalize(Source(true, true, Field("saturate", 0)), 13, 2));
        Assert.Null(OnnxOperations.Normalize(Source(true, true, Field("axis", 0), Field("axis", 1)), 25, 2));
        Assert.Null(OnnxOperations.Normalize(Source(true, true, Field("saturate", 3)), 25, 2));
        var op = Assert.IsType<LinearQuantization>(OnnxOperations.Normalize(
            Source(true, true, Field("precision", 1), Field("output_dtype", 3)), 25, 2));
        var fp = new TensorSpec(ScalarType.Float32, [2, 3]);
        var signed = new TensorSpec(ScalarType.Int8, [3]);
        var scale = new TensorSpec(ScalarType.Float32, [3]);
        Assert.Equal(ScalarType.Int8, RegionShapes.Infer(op, [fp, scale, signed]).Type);
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(op, [fp, scale, new(ScalarType.UInt8, [3])]));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(op, [fp, scale, new(ScalarType.Int8, [])]));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(op, [fp, signed, signed]));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(new LinearQuantization(true, false, null), [fp, scale]));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(new LinearQuantization(false, true),
            [new(ScalarType.UInt8, [2, 3]), scale, signed]));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(new LinearQuantization(true, false, 0), [fp, scale]));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(new TensorOperation(OperationKind.Add), [signed, signed]));
    }

    [Fact]
    public void TrainingRoundsBeforeAddingTheOddZeroPointAndUsesAnExactMask()
    {
        var fp = new TensorSpec(ScalarType.Float32, [7]);
        var mask = new TensorSpec(ScalarType.Bool, [7]);
        var schema = AtenOperations.Resolve("fake_quantize_per_tensor_affine", "")!;
        var op = AtenOperations.BindCall(schema, [fp], new(new AtenNumber("scale", .5),
            new AtenInteger("zero_point", 3), new AtenInteger("quant_min", 0), new AtenInteger("quant_max", 7))).Operation;
        Assert.Equal(new FakeQuantization(.5f, 3, 0, 7), Assert.IsType<FakeQuantization>(op));
        var gradient = new QuantizationGradient();
        var region = new Runtime.TensorRegion([fp, mask], [new(op, [0]), new(gradient, [0, 1])], [2, 3], 1024);
        var actual = Execute(region, [Bytes(-10, -1.25f, -.25f, 0, .25f, .75f, 50), [0, 1, 1, 1, 1, 1, 0]]);
        Assert.Equal(Bytes(-1.5f, -1, 0, 0, 0, 1, 2), actual[0]);
        Assert.Equal(Bytes(-0f, -1.25f, -.25f, 0, .25f, .75f, 0), actual[1]);
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(gradient, [fp, new(ScalarType.Bool, [1])]));
        Assert.Throws<NotSupportedException>(() => new FakeQuantization(1, 0, 1, 9));
        Assert.Throws<NotSupportedException>(() => new FakeQuantization(0, 3, -8, 7));
    }

    private static IReadOnlyList<byte[]> Execute(Runtime.TensorRegion region, byte[][] data) =>
        new RegionRuntime([OrtRegionBackend.Cpu(1)]).Execute(region, data, default, default).Tensors;

    private static byte[] Bytes(params float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();

    private static AttributeProto Field(string name, long value) =>
        new() { Name = name, Type = AttributeKind.Int, I = value };

    private static NodeProto Source(bool encode, bool zero, params AttributeProto[] fields)
    {
        var node = new NodeProto { OpType = encode ? "QuantizeLinear" : "DequantizeLinear",
            Input = { "data", "scale" }, Output = { "result" } };
        if (zero) node.Input.Add("zero");
        node.Attribute.AddRange(fields);
        return node;
    }
}
