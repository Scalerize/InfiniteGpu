using System.Runtime.InteropServices;
using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Onnx;
using Xunit;
using Region = InfiniteGPU.Runtime.TensorRegion;
using Attr = Onnx.AttributeProto.Types.AttributeType;

namespace InfiniteGPU.RuntimeTests;

public sealed class TypeConversionTests
{
    private static readonly RegionRuntime Cpu = new([OrtRegionBackend.Cpu(1)]);
    private static readonly TensorSpec Matrix = new(ScalarType.Float32, [2, 4]);

    [Theory]
    [InlineData(7)]
    [InlineData(9)]
    [InlineData(13)]
    [InlineData(19)]
    [InlineData(21)]
    [InlineData(23)]
    [InlineData(24)]
    [InlineData(25)]
    public void OnnxAndTorchShareTheSameLogicalConversion(int opset)
    {
        var node = new NodeProto
        {
            OpType = "Cast", Input = { "values" }, Output = { "mask" },
            Attribute = { Integer("to", (int)ScalarType.Bool) }
        };
        if (opset >= 19) node.Attribute.Add(Integer("saturate", 0));
        if (opset >= 24) node.Attribute.Add(new AttributeProto
            { Name = "round_mode", Type = Attr.String, S = ByteString.CopyFromUtf8("nearest") });
        var op = Assert.IsType<TensorConversion>(OnnxOperations.Normalize(node, opset, 2));
        foreach (var (name, overload) in new[] { ("to", "dtype"), ("to", "dtype_layout"), ("_to_copy", "") })
        {
            var schema = AtenOperations.Resolve(name, overload)!;
            var translated = AtenOperations.Bind(schema, [Matrix], new(new AtenType("dtype", ScalarType.Bool)));
            Assert.Equal(op, translated);
        }
        var region = new Region([Matrix], [new(op, [0])], [1], 256);
        float[] values = [-.1f, 0, -0f, .1f, 2, -3, float.NaN, float.NegativeInfinity];
        var result = Cpu.Execute(region, [Bytes(values)], default, default).Tensors.Single();
        Assert.Equal(new byte[] { 1, 0, 0, 1, 1, 1, 1, 1 }, result);
        Assert.Equal(ScalarType.Bool, region.Values[^1].Type);
        // The unfused Equal/Not comparison needs an intermediate mask and one scalar zero.
        Assert.Equal(Matrix.Bytes + 2 * values.Length + sizeof(float), region.TensorBytes);
    }

    [Theory]
    [InlineData(15)]
    [InlineData(19)]
    [InlineData(21)]
    [InlineData(23)]
    [InlineData(24)]
    [InlineData(25)]
    public void CastLikeUsesOnlyTheSecondTypeAndPreservesShape(int opset)
    {
        var node = new NodeProto { OpType = "CastLike", Input = { "x", "other" }, Output = { "y" } };
        var op = Assert.IsType<TensorConversion>(OnnxOperations.Normalize(node, opset, 2));
        var scalar = new TensorSpec(ScalarType.Int64, []);
        foreach (var (name, overload) in new[] { ("type_as", ""), ("to", "other") })
        {
            var schema = AtenOperations.Resolve(name, overload)!;
            Assert.Equal(op, AtenOperations.Bind(schema, [Matrix, scalar], new()));
        }
        var region = new Region([Matrix, scalar], [new(op, [0, 1])], [2], 256);
        Assert.Equal(Matrix.Dimensions.ToArray(), region.Values[2].Dimensions.ToArray());
        var input = Bytes([-3.9f, -.9f, -0f, 4.5f, 1, 2, 3, 10.99f]);
        var result = Cpu.Execute(region, [input, BitConverter.GetBytes(85L)], default, default).Tensors.Single();
        Assert.Equal(new long[] { -3, 0, 0, 4, 1, 2, 3, 10 }, MemoryMarshal.Cast<byte, long>(result).ToArray());
        node.Attribute.Add(Integer("to", 1));
        Assert.Null(OnnxOperations.Normalize(node, opset, 2));
    }

    [Fact]
    public void CalibrationSeparatesAllConversionPairs()
    {
        var probes = ProbeKind.All().Where(p => p.PrecisionMethod == null &&
            p.Operation is OperationKind.Cast or OperationKind.CastLike).ToArray();
        ScalarType[] types = [ScalarType.Float32, ScalarType.Int64, ScalarType.Bool];
        var supported = from op in new[] { OperationKind.Cast, OperationKind.CastLike }
                        from source in types
                        from target in types
                        select new ProbeKind(op, source, target);
        Assert.Equal(supported.Prepend(new(OperationKind.Cast, ScalarType.Int32, ScalarType.Float32))
            .OrderBy(x => (x.Operation, x.Type, x.Output)), probes.OrderBy(x => (x.Operation, x.Type, x.Output)));
        foreach (var key in probes)
        {
            var probe = new CalibrationProbe(key, 8);
            Assert.Equal(key, ProbeKind.Of(probe.Program, probe.Program.Steps[0]));
            var (data, expected) = probe.Data(1);
            Assert.Equal(expected, Cpu.Execute(probe.Program, data, default, default).Tensors.Single());
        }
    }

    [Fact]
    public void NoOpConversionsCannotExposeAnAliasOrChangeOtherOperations()
    {
        var same = new AtenType("dtype", ScalarType.Float32);
        var schema = AtenOperations.Resolve("to", "dtype")!;
        Assert.Throws<NotSupportedException>(() => AtenOperations.Bind(schema, [Matrix], new(same)));
        Assert.IsType<TensorConversion>(AtenOperations.Bind(schema, [Matrix], new(same, new AtenFlag("copy", true))));
        Assert.IsType<TensorConversion>(AtenOperations.BindCall(schema, [Matrix], new(same), internalView: true).Operation);
        Assert.Throws<NotSupportedException>(() => AtenOperations.Bind(schema, [Matrix],
            new(new AtenType("dtype", ScalarType.Bool), new AtenFlag("non_blocking", true))));
        Assert.Throws<InvalidDataException>(() => AtenOperations.Bind(schema, [Matrix],
            new(new AtenType("dtype", ScalarType.Float16))));
        var sum = AtenOperations.Resolve("sum", "")!;
        Assert.Throws<InvalidDataException>(() => AtenOperations.Bind(sum, [Matrix],
            new(new AtenType("dtype", ScalarType.Int64))));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TensorConversion(ScalarType.String));
    }

    [Fact]
    public void InvalidAttributesAndFutureElementTypesRemainOutsideTheCommonSubset()
    {
        var node = new NodeProto { OpType = "Cast", Input = { "x" }, Output = { "y" } };
        Assert.Null(OnnxOperations.Normalize(node, 13, 1));
        foreach (long value in new[] { 0L, -1, 16, (1L << 32) + 1 })
        {
            node.Attribute.Clear();
            node.Attribute.Add(Integer("to", value));
            Assert.Null(OnnxOperations.Normalize(node, 25, 1));
        }
        node.Attribute.Clear();
        node.Attribute.Add(Integer("to", 7));
        node.Attribute.Add(Integer("saturate", 0));
        Assert.Null(OnnxOperations.Normalize(node, 13, 1));
        node.Attribute[1].I = 2;
        Assert.Null(OnnxOperations.Normalize(node, 19, 1));
        node.Attribute[1] = Integer("to", 7);
        Assert.Null(OnnxOperations.Normalize(node, 19, 1));
        node.Attribute[1] = new AttributeProto { Name = "round_mode", Type = Attr.String, S = ByteString.CopyFromUtf8("invalid") };
        Assert.Null(OnnxOperations.Normalize(node, 25, 1));
    }

    private static AttributeProto Integer(string name, long value) => new() { Name = name, Type = Attr.Int, I = value };
    private static byte[] Bytes(float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
}
