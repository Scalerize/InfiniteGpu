using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.Delegation;
using InfiniteGPU.Runtime.OnnxRuntime;
using Xunit;
using Xunit.Abstractions;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class MatrixDiagonalTests(ITestOutputHelper log)
{
    [Theory]
    [InlineData(OperationKind.Diagonal, 272)]
    [InlineData(OperationKind.DiagonalScatter, 464)]
    [InlineData(OperationKind.DiagonalEmbedding, 392)]
    public void ReversedAxesAndNonSquareBatchesUseOneSharedIndexList(OperationKind kind, long bytes)
    {
        var matrix = new TensorSpec(ScalarType.Float32, [2, 3, 4]);
        var line = new TensorSpec(ScalarType.Float32, [3, 2]);
        TensorSpec[] inputs = kind switch
        {
            OperationKind.Diagonal => [matrix],
            OperationKind.DiagonalEmbedding => [line],
            _ => [matrix, line]
        };
        var operation = new MatrixDiagonal(kind, -1, -1, 0,
            kind == OperationKind.DiagonalEmbedding ? [2, 3, 4] : []);
        var addresses = new int[] { 1, 14, 5, 18, 9, 22 };
        Region Build(long limit) => new(inputs, [new(operation, [.. Enumerable.Range(0, inputs.Length)])], [inputs.Length], limit);
        var program = Build(bytes);
        Assert.Equal(bytes, program.TensorBytes);
        Assert.Throws<InvalidDataException>(() => Build(bytes - 1));
        Assert.Equal((bytes - inputs.Sum(t => t.Bytes)) / sizeof(float), RegionWork.Estimate(program));
        var portable = RegionModel.Compile(program, default);
        PortableRoundTrip.Check(program, portable);
        Assert.Throws<InvalidDataException>(() => PortableRegionGraph.Read(portable, default));
        float[] values = Enumerable.Range(1, 24).Select(i => (float)i).ToArray();
        float[] changes = [-2, -0f, 4, -5, 8, 1];
        byte[][] data = kind switch
        {
            OperationKind.Diagonal => [Bytes(values)],
            OperationKind.DiagonalEmbedding => [Bytes(changes)],
            _ => [Bytes(values), Bytes(changes)]
        };
        var expected = kind switch
        {
            OperationKind.Diagonal => addresses.Select(i => values[i]).ToArray(),
            OperationKind.DiagonalEmbedding => new float[values.Length],
            _ => values.ToArray()
        };
        if (kind != OperationKind.Diagonal)
            for (int i = 0; i < changes.Length; ++i) expected[addresses[i]] = changes[i];
        Verify(program, data, expected);
    }

    [Theory]
    [InlineData(true, 184)]
    [InlineData(false, 144)]
    public void TraceAndProjectionUseTheOriginalRectangularExtent(bool reverse, long bytes)
    {
        var shape = new long[] { 3, 4 };
        var operation = reverse ? new MatrixDiagonal(OperationKind.TraceGradient, matrixShape: shape) :
            new MatrixDiagonal(OperationKind.Trace);
        Region Build(long limit) => new([new(ScalarType.Float32, reverse ? [] : shape)], [new(operation, [0])], [1], limit);
        var program = Build(bytes);
        Assert.Equal(bytes, program.TensorBytes);
        Assert.Throws<InvalidDataException>(() => Build(bytes - 1));
        if (reverse) Verify(program, [Bytes([-3])], [-3, 0, 0, 0, 0, -3, 0, 0, 0, 0, -3, 0]);
        else Verify(program, [Bytes([16777216, 2, 3, 4, 5, 1, 7, 8, 9, 10, -16777216, 12])], [1]);
    }

    [Fact]
    public void RejectsEscapingViewsEmptyDiagonalsWrongShapesAndOutOfRangeAxesBeforeLowering()
    {
        var matrix = new TensorSpec(ScalarType.Float32, [2, 3]);
        foreach (string name in new[] { "diagonal", "linalg_diagonal" })
            Assert.Throws<NotSupportedException>(() =>
                AtenOperations.Bind(AtenOperations.Resolve(name, "")!, [matrix], new()));
        foreach (long offset in new[] { -2L, 3, long.MinValue, long.MaxValue })
            Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(new MatrixDiagonal(OperationKind.Diagonal, offset), [matrix]));
        foreach (long axis in new[] { -3L, -1, 1, 2 })
            Assert.Throws<InvalidDataException>(() =>
                RegionShapes.Infer(new MatrixDiagonal(OperationKind.Diagonal, rowAxis: axis), [matrix]));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(new MatrixDiagonal(OperationKind.DiagonalScatter),
            [matrix, new(ScalarType.Float32, [1])]));
        Assert.Throws<InvalidDataException>(() =>
            RegionShapes.Infer(new MatrixDiagonal(OperationKind.DiagonalEmbedding), [new(ScalarType.Float32, [])]));
        Assert.Throws<InvalidDataException>(() =>
            RegionShapes.Infer(new MatrixDiagonal(OperationKind.TraceGradient, matrixShape: [2, 2]), [matrix]));
    }

    private void Verify(Region program, byte[][] data, float[] expected)
    {
        using var session = OrtRegionBackend.Cpu(1).Compile(program, default);
        Assert.Equal(Bytes(expected), Assert.Single(session.Run(data, default)));
        StrictGpuOracle.VerifyIfRequested(log, program, data, [Bytes(expected)]);
    }

    private static byte[] Bytes(float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
}
