using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using InfiniteGPU.Runtime.PyTorch;
using Onnx;
using Xunit;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class SelectionBridgeTests
{
    private static readonly RegionRuntime Cpu = new([OrtRegionBackend.Cpu(1)]);
    private static readonly FxRegionExecutor Executor = new(Cpu, default, 1 << 20);
    private static FxTensor Reals(int[] shape, params float[] values) =>
        new(FxElementType.Float32, shape, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());
    private static FxTensor Indices(int[] shape, params long[] values) =>
        new(FxElementType.Int64, shape, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());

    [Theory]
    [InlineData("nonzero")]
    [InlineData("argwhere")]
    public void CoordinatesKeepLexicographicRowOrderAndMayBeEmpty(string name)
    {
        FxRegion source = new(0, 1, [new(FxOp.Aten, 0, Call: new(name, "", [0], new()))], [1]);
        var x = Reals([2, 2], 0, float.NaN, 1, -0f);
        var binding = FxBinding.ForExecution(source, [x], 4096, false, default);
        var program = binding.Program;
        Assert.True(program.HasVariableOutputs);
        Assert.Equal(0, program.Values[^1].VariableAxis);
        Assert.Equal("Transpose", ModelProto.Parser.ParseFrom(RegionModel.Compile(program, default)).Graph.Node[^1].OpType);
        Assert.Throws<InvalidDataException>(() =>
            new Region([program.Values[0]], program.Steps, [1], program.TensorBytes - 1));
        var result = Assert.Single(Executor.Execute(source, [x], default));
        Assert.Equal([2, 2], result.Shape);
        Assert.Equal(Indices([2, 2], 0, 1, 1, 0).Data, result.Data);
        var empty = Assert.Single(Executor.Execute(source, [Reals([2, 2], 0, 0, 0, 0)], default));
        Assert.Equal([0, 2], empty.Shape);
        Assert.Empty(empty.Data);
        empty.ValidateResult();
        Assert.Throws<InvalidDataException>(empty.Validate);
        foreach (var invalid in new[]
        {
            Indices([0, 3]), Indices([2, 0]), Indices([0, 0]), Indices([1, 2], 2, 0),
            Indices([2, 2], 0, 1, 0, 1), Indices([2, 2], 1, 0, 0, 1), Indices([5, 2], new long[10]),
            Reals([0, 2])
        })
            Assert.Throws<InvalidDataException>(() => binding.ValidateOutputs([invalid]));
    }

    [Fact]
    public void UniqueSharesOneKernelAndChecksEveryPortAgainstTheActualLength()
    {
        FxAtenCall call = new("_unique2", "", [0],
            new(new AtenFlag("return_inverse", true), new AtenFlag("return_counts", true)));
        FxRegion source = new(0, 1,
            [.. Enumerable.Range(0, 3).Select(i => new FxStep(FxOp.Aten, 0, Call: call with { Output = i }))],
            [1, 2, 3]);
        var values = Reals([2, 2], 4, 1, 4, 4);
        var binding = FxBinding.ForExecution(source, [values], 1 << 16, false, default);
        var graph = ModelProto.Parser.ParseFrom(RegionModel.Compile(binding.Program, default)).Graph;
        Assert.Single(graph.Node, n => n.OpType == "Unique");
        Assert.Single(graph.Node, n => n.OpType == "Reshape");
        var result = Executor.Execute(source, [values], default);
        Assert.Equal(Reals([2], 1, 4).Data, result[0].Data);
        Assert.Equal([2, 2], result[1].Shape);
        Assert.Equal(Indices([2, 2], 1, 0, 1, 1).Data, result[1].Data);
        Assert.Equal(Indices([2], 1, 3).Data, result[2].Data);
        Assert.Throws<InvalidDataException>(() => binding.ValidateOutputs(
            [result[0], Indices([2, 2], 0, 2, 1, 0), result[2]]));
        foreach (var count in new[] { Indices([1], 4), Indices([2], 0, 4), Indices([2], 3, 5) })
            Assert.Throws<InvalidDataException>(() => binding.ValidateOutputs([result[0], result[1], count]));
        Assert.Throws<NotSupportedException>(() =>
            FxBinding.ForExecution(source, [Reals([2, 2], float.NaN, 1, 2, 3)], 1 << 16, false, default));
    }

    [Fact]
    public void MaskSelectKeepsItsOwnEmptyShapeAndRejectsUnsupportedBroadcasts()
    {
        FxRegion source = new(0, 2, [new(FxOp.Aten, 0, Call: new("masked_select", "", [0, 1], new()))], [2]);
        var x = Reals([2, 2], 1, 0, -2, 1);
        var mask = new FxTensor(FxElementType.Bool, [2, 2], [0, 0, 0, 0]);
        Assert.Equal([0], Assert.Single(Executor.Execute(source, [x, mask], default)).Shape);
        Assert.Throws<InvalidDataException>(() =>
            Executor.Execute(source, [x, new(FxElementType.Bool, [2], [0, 1])], default));
        Assert.Throws<InvalidDataException>(() => FxTensor.ResultByteCount(FxElementType.Int64, [0, 0]));
        Assert.Throws<InvalidDataException>(() => FxTensor.ResultByteCount(FxElementType.Int64, [0, int.MaxValue]));
    }

    [Fact]
    public void SyntheticProbesUseTheRequestedLayout()
    {
        var views = ProbeKind.All().Where(p => p.Selection is { View: not SelectionView.Standard }).ToArray();
        // Eight items and seed two retain five coordinates and four runs.
        // The inverse map keeps the input grid unless a single axis was requested.
        (DataSelection Selection, ScalarType Input, long[] Dimensions)[] layouts =
        [
            (DataSelection.ForView(OperationKind.NonZero, SelectionView.CoordinateRows), ScalarType.Float32, [5, 2]),
            (DataSelection.ForView(OperationKind.Compress, SelectionView.MaskGrid), ScalarType.Float32, [5]),
            (DataSelection.ForView(OperationKind.Unique, SelectionView.InverseGrid), ScalarType.Float32, [8, 1]),
            (DataSelection.Column(0), ScalarType.Bool, [5]),
            (DataSelection.Column(1), ScalarType.Bool, [5]),
            (DataSelection.Runs(null, 0), ScalarType.Float32, [4]),
            (DataSelection.Runs(null, 2), ScalarType.Float32, [8, 1]),
            (DataSelection.Runs(null, 3), ScalarType.Float32, [4]),
            (DataSelection.Runs(1, 0), ScalarType.Float32, [1, 4]),
            (DataSelection.Runs(1, 2), ScalarType.Float32, [8]),
            (DataSelection.Runs(1, 3), ScalarType.Float32, [4])
        ];
        Assert.Equal(layouts.Length, views.Length);
        foreach (var (selection, type, shape) in layouts)
        {
            var kind = Assert.Single(views, p => p.Selection == selection);
            Assert.Equal(type, kind.Type);
            Assert.Equal(2, kind.SelectionRank);
            var probe = new CalibrationProbe(kind, 8);
            Assert.Equal(selection, Assert.IsType<DataSelection>(Assert.Single(probe.Program.Steps).Operation));
            var (input, expected) = probe.Data(2);
            var result = Cpu.Execute(probe.Program, input, default, default);
            Assert.Equal(expected, Assert.Single(result.Tensors));
            var dimensions = probe.Program.HasVariableOutputs
                ? Assert.Single(result.OutputDimensions) : probe.Program.Values[^1].Dimensions;
            Assert.Equal(shape, dimensions.ToArray());
        }
    }
}
