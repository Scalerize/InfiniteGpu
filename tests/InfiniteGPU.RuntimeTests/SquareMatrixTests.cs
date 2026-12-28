using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;
using TensorRegion = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class SquareMatrixTests
{
    [Fact]
    public void ReferenceGraphsAndProbesAgreeOnSignedBatchedDeterminants()
    {
        using var options = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
        var runtime = new RegionRuntime([OrtRegionBackend.Cpu(1)]);
        var op = new TensorOperation(OperationKind.Det);
        var square = new TensorRegion([new(ScalarType.Float32, [2, 1, 2, 3, 3])], [new(op, [0])], [1], 8192);
        Assert.Equal([2L, 1, 2], square.Values[^1].Dimensions.ToArray());
        byte[][] data = [Bytes([
            2, -1, 0, 0, 3, 4, 0, 0, -5,
            1, 2, 3, 0, 0, 0, 7, 8, 9,
            0, 1, 0, 1, 0, 0, 0, 0, 1,
            3, 2, -1, 2, -2, 4, -1, .5f, -1])];
        float[] expected = [-30, 0, -1, -3];
        var original = ModelProto.Parser.ParseFrom(RegionModel.Compile(square, default));
        foreach (int version in new[] { 11, 22 })
        {
            original.OpsetImport.Single().Version = version;
            var parsed = OnnxOperations.Normalize(Assert.Single(original.Graph.Node), version, 5);
            Assert.Equal(op, parsed);
            Compare(expected, OnnxRevisionTests.RunOriginal(original, square, data, options));
        }
        Compare(expected, Assert.Single(runtime.Execute(square, data, default, default).Tensors));
        var scalar = new TensorRegion([new(ScalarType.Float32, [1, 1])], [new(op, [0])], [1], 256);
        Assert.Empty(scalar.Values[^1].Dimensions);
        Compare([-3], Assert.Single(runtime.Execute(scalar, [Bytes([-3])], default, default).Tensors));
        foreach (var key in ProbeKind.All().Where(p => p.Operation is OperationKind.Det or OperationKind.MatrixPower))
        {
            var probe = new CalibrationProbe(key, 17);
            var (sample, reference) = probe.Data(2301);
            Assert.Equal(key, ProbeKind.Of(probe.Program, Assert.Single(probe.Program.Steps)));
            Compare(MemoryMarshal.Cast<byte, float>(reference),
                Assert.Single(runtime.Execute(probe.Program, sample, default, default).Tensors));
        }
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 0)]
    [InlineData(2, 1)]
    [InlineData(3, 2)]
    [InlineData(5, 3)]
    [InlineData(16, 4)]
    [InlineData(31, 8)]
    [InlineData(int.MaxValue, 60)]
    public void PowersUseLogarithmicallyManyProducts(int exponent, int count)
    {
        var op = new MatrixPower(exponent);
        Assert.Equal(count, op.Multiplications);
        var runtime = new RegionRuntime([OrtRegionBackend.Cpu(1)]);
        foreach (long[] shape in new long[][] { [2, 2], [1, 2, 2], [1, 1, 2, 2] })
        {
            var graph = new TensorRegion([new(ScalarType.Float32, shape)], [new(op, [0])], [1], 4096);
            var model = ModelProto.Parser.ParseFrom(RegionModel.Compile(graph, default));
            Assert.Equal(count, model.Graph.Node.Count(node => node.OpType == "MatMul"));
            var output = runtime.Execute(graph, [Bytes([0, 1, 1, 0])], default, default);
            Compare((exponent & 1) == 0 ? [1, 0, 0, 1] : [0, 1, 1, 0], Assert.Single(output.Tensors));
        }
    }

    [Fact]
    public void MatrixOperationsRejectMalformedShapesAndExcessiveMemoryBeforeExecution()
    {
        var node = new NodeProto { OpType = "Det", Input = { "input" }, Output = { "output" } };
        Assert.Null(OnnxOperations.Normalize(node, 11, 1));
        Assert.Null(OnnxOperations.Normalize(node, 10, 2));
        var scalar = new TensorOperation(OperationKind.Det);
        foreach (var operation in new PortableOperation[] { scalar, new MatrixPower(0), new MatrixPower(3) })
        {
            Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(operation, [new(ScalarType.Float32, [2, 3])]));
            Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(operation, [new(ScalarType.Int64, [2, 2])]));
        }
        Assert.Throws<InvalidDataException>(() => new MatrixPower(-1));
        Assert.Throws<InvalidDataException>(() => new MatrixPower(long.MaxValue));
        var matrix = new TensorSpec(ScalarType.Float32, [10, 10]);
        Assert.Throws<InvalidDataException>(() => new TensorRegion([matrix],
            [new(new MatrixPower(17), [0])], [1], matrix.Bytes * 2));
    }

    private static void Compare(ReadOnlySpan<float> expected, byte[] bytes)
    {
        var actual = MemoryMarshal.Cast<byte, float>(bytes);
        Assert.Equal(expected.Length, actual.Length);
        for (int i = 0; i < actual.Length; ++i) Assert.InRange(Math.Abs(actual[i] - expected[i]), 0, 2e-5f);
    }

    private static byte[] Bytes(float[] data) => MemoryMarshal.AsBytes(data.AsSpan()).ToArray();
}
