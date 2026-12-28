using System.Runtime.InteropServices;
using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;
using TensorRegion = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class BitTransformTests
{
    [Fact]
    public void ThePortableOperatorsAgreeWithOnnxAndAnIndependentIntegerReference()
    {
        using var options = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
        var runtime = new RegionRuntime([OrtRegionBackend.Cpu(1)]);
        int checkedPaths = 0, onnxPaths = 0;
        foreach (var key in ProbeKind.All().Where(p => BitTransform.Supports(p.Operation)))
        {
            var probe = new CalibrationProbe(key, 13);
            var (data, expected) = probe.Data(9313);
            var program = probe.Program;
            var step = Assert.Single(program.Steps);
            Assert.Equal(key, ProbeKind.Of(program, step));
            var actual = Assert.Single(runtime.Execute(program, data, default, default).Tensors);
            Assert.Equal(expected, actual);
            checkedPaths++;
            if (step.Operation is BitTransform { Arithmetic: true }) continue;
            var original = ModelProto.Parser.ParseFrom(RegionModel.Compile(program, default));
            int version = key.Operation == OperationKind.BitShift ? 11 : 18;
            original.OpsetImport.Single().Version = version;
            var node = Assert.Single(original.Graph.Node);
            var operation = Assert.IsType<BitTransform>(OnnxOperations.Normalize(node, version, 2));
            Assert.Equal(step.Operation, operation);
            Assert.Equal(expected, OnnxRevisionTests.RunOriginal(original, program, data, options));
            onnxPaths++;
        }
        Assert.Equal(20, checkedPaths);
        Assert.Equal(18, onnxPaths);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SignedShiftsBroadcastTheCountAndPreserveNegativeInputs(bool right)
    {
        var op = new BitTransform(OperationKind.BitShift, right, arithmetic: true);
        var graph = new TensorRegion([new(ScalarType.Int64, [6, 1]), new(ScalarType.Int64, [1, 7])],
            [new(op, [0, 1])], [2], 4096);
        long[] x = [long.MinValue, long.MaxValue, -1, 1, -227, 3957849165421420360L];
        long[] counts = [0, 1, 13, 30, 32, 62, 63];
        var result = new RegionRuntime([OrtRegionBackend.Cpu(1)]).Execute(graph, [Bytes(x), Bytes(counts)], default, default);
        var expected = x.SelectMany(n => counts.Select(c => right ? n >> (int)c : n << (int)c)).ToArray();
        Assert.Equal(expected, MemoryMarshal.Cast<byte, long>(Assert.Single(result.Tensors)).ToArray());
        counts[6] = 64;
        Assert.Throws<InvalidDataException>(() => graph.ValidateIndexedInputs([Bytes(x), Bytes(counts)], default));
        counts[6] = -1;
        Assert.Throws<InvalidDataException>(() => graph.ValidateIndexedInputs([Bytes(x), Bytes(counts)], default));
    }

    [Fact]
    public void InvalidTypesDirectionsAndCountsAreRejected()
    {
        var raw = new NodeProto { OpType = "BitShift", Input = { "data", "count" }, Output = { "output" } };
        Assert.Null(OnnxOperations.Normalize(raw, 18, 2));
        var direction = new AttributeProto { Type = AttributeProto.Types.AttributeType.String, Name = "direction",
            S = ByteString.CopyFromUtf8("ROTATE") };
        raw.Attribute.Add(direction);
        Assert.Null(OnnxOperations.Normalize(raw, 18, 2));
        direction.S = ByteString.CopyFromUtf8("RIGHT");
        Assert.Null(OnnxOperations.Normalize(raw, 10, 2));
        var op = Assert.IsType<BitTransform>(OnnxOperations.Normalize(raw, 11, 2));
        Assert.False(op.Arithmetic);
        Assert.True(op.ShiftRight);
        raw.Attribute.Add(direction.Clone());
        Assert.Null(OnnxOperations.Normalize(raw, 11, 2));
        TensorSpec bytes = new(ScalarType.UInt8, [2]);
        TensorSpec longs = new(ScalarType.Int64, [2]);
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(op, [longs, longs]));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(new BitTransform(OperationKind.BitwiseAnd), [bytes, longs]));
        var graph = new TensorRegion([bytes, bytes], [new(op, [0, 1])], [2], 1024);
        Assert.Throws<InvalidDataException>(() => graph.ValidateIndexedInputs([[127, 128], [7, 8]], default));
        Assert.Throws<NotSupportedException>(() => new TensorRegion([bytes, bytes],
            [new(new BitTransform(OperationKind.BitwiseNot), [0]), new(op, [0, 2])], [3], 1024));
    }

    private static byte[] Bytes(long[] data) => MemoryMarshal.AsBytes(data.AsSpan()).ToArray();
}
