using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Onnx;
using Xunit;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class RunSelectionTests
{
    private static readonly RegionRuntime Cpu = new([OrtRegionBackend.Cpu(1)]);
    private const int Budget = 1 << 20;
    private static byte[] Indices(params long[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
    private static byte[] Values(params float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();

    [Fact]
    public void AllNewProbesRunAtSingletonAndOddWidths()
    {
        var probes = ProbeKind.All().Where(p => p.Selection?.View is
            SelectionView.CoordinateColumn or SelectionView.Consecutive).ToArray();
        Assert.Equal(8, probes.Distinct().Count());
        foreach (var key in probes)
        foreach (int side in new[] { 1, 5 })
        {
            var sample = new CalibrationProbe(key, side);
            var (input, expected) = sample.Data(3);
            var program = sample.Program;
            Assert.Equal(key, ProbeKind.Of(program, program.Steps[0]));
            Assert.Equal(expected, Assert.Single(Cpu.Execute(program, input, default, default).Tensors));
        }
    }

    [Fact]
    public void CoordinateColumnsShareOneNonZeroAndCannotDisagreeOnLength()
    {
        var parts = Enumerable.Range(0, 3).Select(i => new RegionStep(DataSelection.Column(i), [0])).ToArray();
        var region = new Region([new(ScalarType.Float32, [2, 1, 3])], parts, [3, 1, 2], Budget);
        var graph = ModelProto.Parser.ParseFrom(RegionModel.Compile(region, default)).Graph;
        Assert.Single(graph.Node.Where(n => n.OpType == "NonZero"));
        byte[] source = Values(9, 0, 0, 0, -5, 2);
        var result = Cpu.Execute(region, [source], default, default);
        Assert.Equal(Indices(0, 1, 2), result.Tensors[0]);
        Assert.Equal(Indices(0, 1, 1), result.Tensors[1]);
        Assert.Equal(Indices(0, 0, 0), result.Tensors[2]);
        Assert.Throws<InvalidDataException>(() => region.ValidateOutputs([source],
            [Indices(0, 1), result.Tensors[1], result.Tensors[2]], [[2], [3], [3]]));
        var empty = Cpu.Execute(region, [new byte[source.Length]], default, default);
        Assert.All(empty.OutputDimensions, dims => Assert.Equal(0L, Assert.Single(dims)));
        Assert.All(empty.Tensors, tensor => Assert.Empty(tensor));
    }

    [Fact]
    public void PortChecksRequireOrderedDistinctCoordinatesAndMatchingRank()
    {
        var call = new FxAtenCall("where", "", [0], new()) { Parts = 2 };
        var input = new FxTensor(FxElementType.Bool, [2, 2], [1, 0, 1, 1]);
        var region = new FxRegion(0, 1, [new(FxOp.Aten, 0, Call: call),
            new(FxOp.Aten, 0, Call: call with { Output = 1 })], [1, 2]);
        var binding = FxBinding.ForExecution(region, [input], Budget, false, default);
        FxTensor Row(params long[] indices) => new(FxElementType.Int64, [indices.Length], Indices(indices));
        binding.ValidateOutputs([Row(0, 1, 1), Row(0, 0, 1)]);
        var empty = FxBinding.ForExecution(region, [input with { Data = new byte[4] }], Budget, false, default);
        empty.ValidateOutputs([Row(), Row()]);
        Assert.Throws<InvalidDataException>(() => binding.ValidateOutputs([Row(), Row(1)]));
        Assert.Throws<InvalidDataException>(() => binding.ValidateOutputs([Row(),
            new FxTensor(FxElementType.Float32, [0], [])]));
        Assert.Throws<InvalidDataException>(() => binding.ValidateOutputs([Row(0, 1), Row(0)]));
        Assert.Throws<InvalidDataException>(() => binding.ValidateOutputs([Row(0, 0), Row(0, 0)]));
        Assert.Throws<InvalidDataException>(() => binding.ValidateOutputs([Row(1, 0), Row(1, 0)]));
        Assert.Throws<InvalidDataException>(() => binding.ValidateOutputs([Row(0, 2), Row(1, 0)]));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(DataSelection.Column(2),
            [new(ScalarType.Bool, [2, 2])]));
    }

    [Fact]
    public void AdjacentRunsCompareWholeSlicesAndRetainNonAdjacentDuplicates()
    {
        var parts = new[] { 0, 2, 3 }.Select(i => new RegionStep(DataSelection.Runs(-1, i), [0])).ToArray();
        var region = new Region([new(ScalarType.Int64, [2, 5])], parts, [3, 2, 1], Budget);
        byte[] source = Indices(8, 8, 8, 8, 8, 2, 2, 3, 3, 2);
        var graph = ModelProto.Parser.ParseFrom(RegionModel.Compile(region, default)).Graph;
        Assert.Single(graph.Node.Where(n => n.OpType == "ReduceMin"));
        var result = Cpu.Execute(region, [source], default, default);
        Assert.Equal(Indices(2, 2, 1), result.Tensors[0]);
        Assert.Equal(Indices(0, 0, 1, 1, 2), result.Tensors[1]);
        Assert.Equal(Indices(8, 8, 8, 2, 3, 2), result.Tensors[2]);
        Assert.Equal(new long[] { 2, 3 }, result.OutputDimensions[2].ToArray());
        Assert.False(DataSelection.Runs(0, 2).Follows(new(OperationKind.Unique, 0, false)));
        Assert.Throws<ArgumentOutOfRangeException>(() => DataSelection.Runs(0, 1));
    }

    [Fact]
    public void InverseMapAndCountsMustDescribeTheSameConsecutiveRuns()
    {
        var call = new FxAtenCall("unique_consecutive", "", [0],
            new(new AtenFlag("return_inverse", true), new AtenFlag("return_counts", true)));
        var fx = new FxRegion(0, 1,
            [.. Enumerable.Range(0, 3).Select(i => new FxStep(FxOp.Aten, 0, Call: call with { Output = i }))],
            [1, 2, 3]);
        var source = new FxTensor(FxElementType.Float32, [2, 3], Values(7, 7, 9, 9, 9, 7));
        var binding = FxBinding.ForExecution(fx, [source], Budget, false, default);
        var values = new FxTensor(FxElementType.Float32, [3], Values(7, 9, 7));
        var inverse = new FxTensor(FxElementType.Int64, [2, 3], Indices(0, 0, 1, 1, 1, 2));
        var counts = new FxTensor(FxElementType.Int64, [3], Indices(2, 3, 1));
        binding.ValidateOutputs([values, inverse, counts]);
        Assert.Throws<InvalidDataException>(() => binding.ValidateOutputs([values, inverse,
            counts with { Data = Indices(1, 3, 2) }]));
        Assert.Throws<InvalidDataException>(() => binding.ValidateOutputs([values,
            inverse with { Data = Indices(0, 0, 2, 1, 1, 1) }, counts]));
    }
}
