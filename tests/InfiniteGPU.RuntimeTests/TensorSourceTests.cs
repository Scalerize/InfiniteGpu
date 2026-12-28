using System.Runtime.InteropServices;
using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Onnx;
using Xunit;
using AttributeKind = Onnx.AttributeProto.Types.AttributeType;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class TensorSourceTests
{
    [Fact]
    public void LiteralPreservesIntegerBitsAndDoesNotRetainTheModelBuffer()
    {
        long[] source = [long.MinValue, 0, (1L << 54) + 1, long.MaxValue];
        var tensor = new TensorProto
        {
            DataType = (int)ScalarType.Int64, Dims = { 2, 2 },
            RawData = ByteString.CopyFrom(MemoryMarshal.AsBytes(source.AsSpan()))
        };
        var node = Constant(new AttributeProto { Name = "value", Type = AttributeKind.Tensor, T = tensor });
        var op = Assert.IsType<TensorLiteral>(OnnxOperations.Normalize(node, 11, -1));
        tensor.RawData = ByteString.Empty;
        tensor.Dims.Clear();
        Assert.Equal(new long[] { 2, 2 }, op.Dimensions);
        Assert.Equal(source, MemoryMarshal.Cast<byte, long>(Execute(op, 68)).ToArray());
        var values = Constant(new AttributeProto { Name = "value_ints", Type = AttributeKind.Ints, Ints = { source } });
        Assert.Null(OnnxOperations.Normalize(values, 11, -1));
        var vector = Assert.IsType<TensorLiteral>(OnnxOperations.Normalize(values, 12, -1));
        Assert.Equal(op.Data.ToArray(), vector.Data.ToArray());
        values.Attribute.Add(new AttributeProto { Name = "value_int", Type = AttributeKind.Int, I = 1 });
        Assert.Null(OnnxOperations.Normalize(values, 12, -1));
    }

    [Fact]
    public void MalformedUnboundedOrExternalLiteralNeverBecomesAnEmbeddedTensor()
    {
        var tensor = new TensorProto { DataType = 1, Dims = { 2 }, FloatData = { 1, 2 } };
        var node = Constant(new AttributeProto { Name = "value", Type = AttributeKind.Tensor, T = tensor });
        tensor.DataLocation = TensorProto.Types.DataLocation.External;
        Assert.Null(OnnxOperations.Normalize(node, 18, -1));
        tensor.DataLocation = TensorProto.Types.DataLocation.Default;
        tensor.RawData = ByteString.CopyFrom(new byte[8]);
        Assert.Null(OnnxOperations.Normalize(node, 18, -1));
        tensor.FloatData.Clear();
        tensor.Dims[0] = long.MaxValue;
        Assert.Null(OnnxOperations.Normalize(node, 18, -1));
        tensor.Dims[0] = 3;
        Assert.Null(OnnxOperations.Normalize(node, 18, -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TensorLiteral(ScalarType.Bool, [1], [2]));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            TensorLiteral.Integers([TensorLiteral.MaximumElements + 1], new long[TensorLiteral.MaximumElements + 1]));
    }

    [Fact]
    public void RangeRequiresAllThreeNamedImmutableScalarsWithTheSameType()
    {
        var node = new NodeProto { OpType = "Range", Input = { "start", "limit", "delta" }, Output = { "out" } };
        TensorProto?[] data = [Long("start", 7), Long("limit", -3), Long("delta", -3)];
        PortableOperation? Read() => OnnxOperations.Normalize(node, 11, 0, sourceParameters: data);
        Assert.Null(OnnxOperations.Normalize(node, 11, 0));
        var series = Assert.IsType<ArithmeticRange>(Read());
        Assert.Equal(4, series.Count);
        Assert.Equal(new long[] { 7, 4, 1, -2 }, MemoryMarshal.Cast<byte, long>(Execute(series, 60)).ToArray());
        data[2] = null;
        Assert.Null(Read());
        data[2] = Long("other", -3);
        Assert.Null(Read());
        data[2] = new TensorProto { Name = "delta", DataType = 1, FloatData = { -3 } };
        Assert.Null(Read());
        data[2] = Long("delta", 0);
        Assert.Null(Read());
        data[2] = Long("delta", 1);
        Assert.Null(Read());

        static TensorProto Long(string id, long value) => new() { Name = id, DataType = 7, Int64Data = { value } };
    }

    [Fact]
    public void InclusiveAndExclusiveProgressionsKeepDifferentEndpointsAndRejectOverflow()
    {
        var exclusive = new ArithmeticRange(1f, 2f, .25f);
        var inclusive = new ArithmeticRange(1f, 2f, .25f, inclusive: true);
        Assert.Equal(4, exclusive.Count);
        Assert.Equal(5, inclusive.Count);
        Assert.Equal(new float[] { 1, 1.25f, 1.5f, 1.75f, 2 }, MemoryMarshal.Cast<byte, float>(Execute(inclusive, 36)).ToArray());
        Assert.Throws<ArgumentOutOfRangeException>(() => new ArithmeticRange(long.MinValue, long.MaxValue, 1L));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ArithmeticRange(0L, 3L, 0L));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ArithmeticRange(1f, float.PositiveInfinity, 1f));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ArithmeticRange(0f, 1f, float.Epsilon));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ArithmeticRange(5f, 5f, 1f));
    }

    private static NodeProto Constant(AttributeProto attribute) =>
        new() { OpType = "Constant", Output = { "out" }, Attribute = { attribute } };

    private static byte[] Execute(PortableOperation operation, int bytes)
    {
        Region Build(long budget) => new([new(ScalarType.Float32, [])], [new(operation, [0])], [1], budget);
        Assert.Throws<InvalidDataException>(() => Build(bytes - 1));
        var region = Build(bytes);
        using var program = OrtRegionBackend.Cpu(1).Compile(region, default);
        return Assert.Single(program.Run([new byte[4]], default));
    }
}
