using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Xunit;

namespace InfiniteGPU.RuntimeTests;

public sealed class SeriesTests
{
    private static TensorSpec F(params long[] shape) => new(ScalarType.Float32, shape);
    private static TensorSpec L(params long[] shape) => new(ScalarType.Int64, shape);
    private static byte[] Floats(params float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
    private static byte[] Longs(params long[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();

    [Fact]
    public void AxisSeparatedScansAndDifferencesNeverMixIndependentColumns()
    {
        var shape = F(4, 2);
        var samples = Floats(1, 2, 4, 2, 3, 10, 7, 2);
        var output = new byte[4 * sizeof(float)];
        ManagedArithmetic.Run(new TensorSeries(OperationKind.Difference, 0, count: 2), [shape],
            [samples], F(2, 2), output, default);
        Assert.Equal(Floats(-4, 8, 5, -16), output);
        var integral = new byte[6 * sizeof(float)];
        ManagedArithmetic.Run(new TensorSeries(OperationKind.CumTrapezoid, -2, variant: true), [shape, F(4)],
            [samples, Floats(-1, 1, 2, 2.5f)], F(3, 2), integral, default);
        Assert.Equal(Floats(5, 4, 8.5f, 10, 11, 13), integral);
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(new TensorSeries(OperationKind.Difference, 1, 2), [shape]));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(new TensorSeries(OperationKind.CumTrapezoid, 1, variant: true),
            [shape, F(4)]));
    }

    [Fact]
    public void NegativeIndicesAreValidatedBeforeAddressingAndMaskedExhaustionIsRejected()
    {
        var op = new TensorSeries(OperationKind.TakeFlat);
        var data = Floats(10, -2, 7);
        var output = new byte[8];
        ManagedArithmetic.Run(op, [F(3), L(2)], [data, Longs(-3, -1)], F(2), output, default);
        Assert.Equal(Floats(10, 7), output);
        foreach (long index in new[] { -4, 3, long.MinValue, long.MaxValue })
            Assert.Throws<InvalidDataException>(() =>
                ManagedArithmetic.Run(op, [F(3), L(2)], [data, Longs(0, index)], F(2), output, default));
        Assert.Throws<InvalidDataException>(() => ManagedArithmetic.Run(new TensorSeries(OperationKind.MaskedScatter),
            [F(2), new(ScalarType.Bool, [2]), F(1)], [Floats(0, 0), new byte[] {1, 1}, Floats(-1)], F(2), output, default));
    }

    [Fact]
    public void PrefixProductGradientIsDefinedAtOneOrMoreZeroFactors()
    {
        var shape = F(3, 3);
        var output = new byte[shape.Bytes];
        ManagedArithmetic.Run(new TensorSeries(OperationKind.CumProdGradient), [shape, shape, shape],
            [Floats(1, 1, 1, 1, 1, 1, 1, 1, 1), Floats(0, 2, 3, 1, 0, 0, 2, 3, 4), Floats(0, 0, 0, 1, 0, 0, 2, 6, 24)],
            shape, output, default);
        Assert.Equal(Floats(9, 0, 0, 1, 1, 0, 16, 10, 6), output);
    }

    [Fact]
    public void StaticCoordinatesIncludeNaNAndDiscardOverflowingMatches()
    {
        var shape = F(2, 3);
        var x = Floats(0, -0f, float.NaN, 10, -1, 0);
        var coordinates = new byte[4 * sizeof(long)];
        ManagedArithmetic.Run(new TensorSeries(OperationKind.NonZeroStatic, count: 2), [shape], [x],
            L(2, 2), coordinates, default);
        Assert.Equal(Longs(0, 2, 1, 0), coordinates);
        var count = new byte[sizeof(long)];
        ManagedArithmetic.Run(new TensorSeries(OperationKind.CountNonZero), [shape], [x], L(), count, default);
        Assert.Equal(Longs(3), count);
        Assert.Throws<InvalidDataException>(() =>
            RegionShapes.Infer(new TensorSeries(OperationKind.CountNonZero, dimensions: [-2, 0]), [shape]));
    }

    [Fact]
    public void FxRejectsOutOfRangeCountsAndPartialCoordinateSentinels()
    {
        FxTensor[] data = [new(FxElementType.Float32, [2, 3], Floats(1, 0, 3, 0, 4, 8))];
        FxBinding Bind(string name, AtenArguments args) =>
            FxBinding.ForExecution(new(0, 1, [new(FxOp.Aten, 0, Call: new(name, "", [0], args)),
                new(FxOp.Aten, 1, Call: new("clone", "", [1], new()))], [2]), data, 4096, false, default);
        var counts = Bind("count_nonzero", new(new AtenInteger("dim", -1)));
        counts.ValidateOutputs([new(FxElementType.Int64, [2], Longs(0, 3))]);
        Assert.Throws<InvalidDataException>(() => counts.ValidateOutputs([new(FxElementType.Int64, [2], Longs(1, 4))]));
        var indices = Bind("nonzero_static", new(new AtenInteger("size", 2), new AtenInteger("fill_value", -2)));
        indices.ValidateOutputs([new(FxElementType.Int64, [2, 2], Longs(1, 2, -2, -2))]);
        foreach (long[] bad in new long[][] { [2, 0], [1, 3], [0, -2], [-2, 1] })
            Assert.Throws<InvalidDataException>(() =>
                indices.ValidateOutputs([new(FxElementType.Int64, [2, 2], Longs(0, 1, bad[0], bad[1]))]));
    }

    [Fact]
    public void NumericalProbesUseTheRegisteredCpuProvider()
    {
        var runtime = new RegionRuntime([OrtRegionBackend.Cpu(1)]);
        foreach (var op in Enum.GetValues<OperationKind>().Where(op => TensorSeries.Supports(op) || SpecialArithmetic.Supports(op)))
        {
            var probe = new CalibrationProbe(ProbeKind.All().First(k => k.Operation == op), 8);
            var (input, expected) = probe.Data(1);
            var result = runtime.Execute(probe.Program, input, default, default);
            Assert.Equal(Processor.Cpu, result.ObservedTarget.Processor);
            Assert.Equal("ManagedCpu", result.ObservedTarget.Provider);
            var bytes = Assert.Single(result.Tensors);
            if (probe.Program.Values[^1].Type != ScalarType.Float32) Assert.Equal(expected, bytes);
            else
            {
                var values = MemoryMarshal.Cast<byte, float>(bytes);
                var reference = MemoryMarshal.Cast<byte, float>(expected);
                for (int i = 0; i < reference.Length; ++i)
                    Assert.True(MathF.Abs(values[i] - reference[i]) < 5e-5f, $"{op} / {i}: got {values[i]} reference {reference[i]}.");
            }
        }
    }
}
