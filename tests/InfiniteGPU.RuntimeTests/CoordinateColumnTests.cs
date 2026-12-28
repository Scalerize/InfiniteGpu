using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Onnx;
using Xunit;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class CoordinateColumnTests
{
    private static readonly RegionRuntime Cpu = new([OrtRegionBackend.Cpu(1)]);
    private static readonly TensorSpec Matrix = new(ScalarType.Float32, [2, 3]);
    private static readonly TensorSpec Vector = new(ScalarType.Int64, [2]);
    private static byte[] F(params float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
    private static byte[] I(params long[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void ListGatherSelectsWholeSlicesOrSinglePositions(int columns)
    {
        var op = IndexedOperation.Columns(OperationKind.GatherND, columns);
        TensorSpec[] shapes = columns == 1 ? [Matrix, Vector] : [Matrix, Vector, Vector];
        var plan = new Region(shapes, [new(op, [.. Enumerable.Range(0, shapes.Length)])],
            [shapes.Length], 4096);
        byte[][] data = [F(1, 2, 3, 4, 5, 6), I(-1, -2)];
        if (columns == 2) data = [.. data, I(-1, 1)];
        var actual = Assert.Single(Cpu.Execute(plan, data, default, default).Tensors);
        Assert.Equal(columns == 1 ? F(4, 5, 6, 1, 2, 3) : F(6, 2), actual);
        var graph = ModelProto.Parser.ParseFrom(RegionModel.Compile(plan, default)).Graph;
        Assert.Equal(columns, graph.Node.Count(n => n.OpType == "Unsqueeze"));
        Assert.Equal(columns - 1, graph.Node.Count(n => n.OpType == "Concat"));
        Assert.Throws<InvalidDataException>(() =>
            new Region(shapes, plan.Steps, plan.Outputs, plan.TensorBytes - 1));
        foreach (long invalid in new[] { long.MinValue, 3L, long.MaxValue })
        {
            data[^1] = I(0, invalid);
            Assert.Throws<InvalidDataException>(() => plan.ValidateIndexedInputs(data, default));
        }
    }

    [Fact]
    public void DuplicatesIncludingWrappedNegativesRequireAnExplicitReduction()
    {
        Region Build(ScatterReduction reduction) =>
            new([Matrix, Vector, Vector, new(ScalarType.Float32, [2])],
                [new(IndexedOperation.Columns(OperationKind.ScatterND, 2, reduction), [0, 1, 2, 3])], [4], 4096);
        byte[][] data = [F(1, 2, 3, 4, 5, 6), I(0, -2), I(-1, 2), F(10, -5)];
        var overwrite = Build(ScatterReduction.None);
        Assert.Throws<InvalidDataException>(() => overwrite.ValidateIndexedInputs(data, default));
        var sum = Build(ScatterReduction.Add);
        Assert.Equal(F(1, 2, 8, 4, 5, 6), Assert.Single(Cpu.Execute(sum, data, default, default).Tensors));
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() => sum.ValidateIndexedInputs(data, cts.Token));
    }

    [Fact]
    public void RejectsMixedShapesMasksOpaqueIndicesAndMismatchedUpdates()
    {
        var index = AtenOperations.Resolve("index", "Tensor")!;
        var update = AtenOperations.Resolve("_unsafe_index_put", "")!;
        Assert.Throws<InvalidDataException>(() => AtenOperations.BindCall(index, [Matrix, Vector,
            new(ScalarType.Int64, [2, 1])], new()));
        Assert.Throws<InvalidDataException>(() => AtenOperations.BindCall(index,
            [Matrix, new(ScalarType.Bool, [2])], new()));
        Assert.Throws<InvalidDataException>(() => AtenOperations.BindCall(index, [Matrix, Vector, Vector, Vector], new()));
        Assert.Throws<InvalidDataException>(() => AtenOperations.BindCall(update, [Matrix, Vector, Vector, Matrix], new()));
        Assert.Throws<InvalidDataException>(() => IndexedOperation.Columns(OperationKind.GatherND, 0));
        Assert.Throws<InvalidDataException>(() => IndexedOperation.Columns(OperationKind.GatherND, 9));
        Assert.Throws<InvalidDataException>(() => IndexedOperation.Columns(OperationKind.ScatterElements, 1));
        Assert.Throws<NotSupportedException>(() => new Region([Matrix],
            [new(new TensorExtent(OperationKind.Shape), [0]),
             new(IndexedOperation.Columns(OperationKind.GatherND, 1), [0, 1])], [2], 4096));
    }

    [Fact]
    public void SyntheticProbesDoNotConflateCoordinatePackingOrWriteEffects()
    {
        var probes = ProbeKind.All().Where(p => p.Coordinates != null).ToArray();
        Assert.Equal(3, probes.Length);
        foreach (var kind in probes)
        {
            var probe = new CalibrationProbe(kind, 8);
            var (input, expected) = probe.Data(3);
            var result = Cpu.Execute(probe.Program, input, default, default);
            Assert.Equal(expected, Assert.Single(result.Tensors));
        }
    }
}
