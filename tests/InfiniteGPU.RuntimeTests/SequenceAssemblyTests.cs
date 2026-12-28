using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.Delegation;
using InfiniteGPU.Runtime.OnnxRuntime;
using Xunit;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class SequenceAssemblyTests
{
    private static TensorSpec F(params long[] shape) => new(ScalarType.Float32, shape);

    [Fact]
    public void MeshCoordinatesFollowIndexingAndBudgetBothShapeConstants()
    {
        var schema = AtenOperations.Resolve("meshgrid", "indexing")!;
        var columns = AtenOperations.BindCall(schema, [F(3), F(2)], new(new AtenText("indexing", "xy")), true, 0, 2);
        Verify(columns.Operation, [F(3)], [[4, 5, 6]], [2, 3], [4, 5, 6, 4, 5, 6], 80, 9);
        var rows = AtenOperations.BindCall(schema, [F(3), F(2)], new(new AtenText("indexing", "ij")), true, 0, 2);
        Verify(rows.Operation, [F(3)], [[4, 5, 6]], [3, 2], [4, 4, 5, 5, 6, 6], 80, 9);
        Assert.Throws<InvalidDataException>(() =>
            AtenOperations.BindCall(schema, [F(3), F(2)], new(new AtenText("indexing", "yx")), true, 1, 2));
        Assert.Throws<InvalidDataException>(() =>
            AtenOperations.BindCall(schema, [F(2, 2), F(2)], new(new AtenText("indexing", "xy")), true, 1, 2));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(rows.Operation, [F(2)]));
        Assert.Throws<InvalidDataException>(() => new MeshCoordinate([int.MaxValue, 2], 1));
    }

    [Fact]
    public void AssembliesChargeEachIntermediateAndMatchRowMajorValues()
    {
        Verify(new SequenceAssembly(OperationKind.FlattenDense), [F(2, 2), F()],
            [[1, 2, 3, 4], [5]], [5], [1, 2, 3, 4, 5], 68, 10);
        Verify(new SequenceAssembly(OperationKind.BlockDiagonal), [F(2, 2), F()],
            [[1, 2, 3, 4], [5]], [3, 3], [1, 2, 0, 3, 4, 0, 0, 0, 5], 208, 23);
        Verify(new SequenceAssembly(OperationKind.CartesianProduct), [F(2), F(3)],
            [[0, 1], [1, 2, 3]], [6, 2], [0, 1, 0, 2, 0, 3, 1, 1, 1, 2, 1, 3], 248, 41);
    }

    [Fact]
    public void FlatChunkRegionsPadTheSelectedAxisAndRejectIncompatiblePrefixes()
    {
        var op = new ChunkConcatenation(-1, 2);
        Verify(op, [F(2, 3), F(2, 2)], [[1, 2, 3, 4, 5, 6], [7, 8, 9, 10]],
            [2, 2, 3], [1, 2, 7, 3, 0, 8, 4, 5, 9, 6, 0, 10], 296, 36);
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(op, [F(2, 3), F(4, 2)]));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(op, [F(2, 3), F(2, 2, 3)]));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(new ChunkConcatenation(1, int.MaxValue), [F(2, 3)]));
        Assert.Throws<InvalidDataException>(() => new ChunkConcatenation(1, 0));
    }

    [Fact]
    public void InvalidRankWidthAndProductOverflowAreRejectedBeforeCompilation()
    {
        var grid = new SequenceAssembly(OperationKind.CartesianProduct);
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(grid, [F(1), F(1, 2)]));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(grid, [F(16384), F(16384)]));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(grid, [F(1)]));
        var flatten = new SequenceAssembly(OperationKind.FlattenDense);
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(flatten, [F(1)]));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(flatten, [F(1), new(ScalarType.Int64, [2])]));
        var diagonal = new SequenceAssembly(OperationKind.BlockDiagonal);
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(diagonal, [F(1, 1, 2)]));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(diagonal, [F(1, 60000), F(60000, 1)]));
    }

    private static void Verify(PortableOperation operation, TensorSpec[] inputs, float[][] values, long[] shape,
        float[] expected, long budget, long work)
    {
        Region Build(long bytes) => new(inputs, [new(operation, [.. Enumerable.Range(0, inputs.Length)])],
            [inputs.Length], bytes);
        var region = Build(budget);
        Assert.Equal(budget, region.TensorBytes);
        Assert.Equal(work, RegionWork.Estimate(region));
        Assert.Throws<InvalidDataException>(() => Build(budget - 1));
        Assert.Equal(shape, region.Values[^1].Dimensions.ToArray());
        var model = RegionModel.Compile(region, default);
        PortableRoundTrip.Check(region, model);
        using var session = OrtRegionBackend.Cpu(1).Compile(region, default);
        byte[][] data = Array.ConvertAll(values, v => MemoryMarshal.AsBytes(v.AsSpan()).ToArray());
        Assert.Equal(MemoryMarshal.AsBytes(expected.AsSpan()).ToArray(), Assert.Single(session.Run(data, default)));
    }
}
