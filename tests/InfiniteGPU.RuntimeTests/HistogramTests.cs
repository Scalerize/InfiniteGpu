using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using Google.Protobuf;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.Delegation;
using InfiniteGPU.Runtime.OnnxRuntime;
using Onnx;
using Xunit;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class HistogramTests
{
    private static byte[] F(params float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
    private static byte[] I(params long[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();

    [Fact]
    public void NonuniformBinsCountEdgesOnceAndDensityIntegratesToOne()
    {
        float[] input = [float.NaN, float.NegativeInfinity, -1.01f, -1, 0, 0, 1, 3, 3.01f, float.PositiveInfinity];
        byte[][] data = [F(input), F(-1, 0, 1, 3), F(100, 100, 100, 1, .5f, 1.5f, 3, 2, 100, 100)];
        TensorSpec[] shapes = [new(ScalarType.Float32, [10]), new(ScalarType.Float32, [4]), new(ScalarType.Float32, [10])];
        var bins = new Histogram(HistogramMethod.Explicit, [3], weighted: true, density: true);
        var edges = new Histogram(HistogramMethod.Explicit, [3], weighted: true, density: true, edgeAxis: 0);
        var program = new Region(shapes, [new(bins, [0, 1, 2]), new(edges, [0, 1, 2])], [3, 4], 4096);
        var runtime = new RegionRuntime([OrtRegionBackend.Cpu(1)]);
        var result = runtime.Execute(program, data, new(Processor.Cpu, false), default);
        Assert.Equal(F(.125f, .25f, .3125f), result.Tensors[0]);
        Assert.Equal(data[1], result.Tensors[1]);
        var wire = RegionModel.CompileCpu(program, default);
        var parsed = ModelProto.Parser.ParseFrom(wire);
        var restored = RegionModel.ReadCpu(parsed, wire, 4096, default);
        RegionPackage.Validate(restored, data, default);
        var remote = RegionRuntime.ManagedOnly.Execute(restored, data, default, default);
        Assert.Equal(result.Tensors[0], remote.Tensors[0]);
        Assert.Equal(result.Tensors[1], remote.Tensors[1]);
        var settings = parsed.Graph.Node[0].Attribute.Single().Ints;
        foreach (var (position, value) in new (int, long)[] { (0, 100), (1, 2), (3, -1), (4, 2),
                     (5, BitConverter.SingleToInt32Bits(float.NaN)), (6, long.MaxValue), (7, 0), (7, 200000) })
        {
            long original = settings[position];
            settings[position] = value;
            Assert.Throws<InvalidDataException>(() => RegionModel.ReadCpu(parsed, parsed.ToByteArray(), 4096, default));
            settings[position] = original;
        }
        Assert.Throws<InvalidDataException>(() =>
            new Region(shapes, program.Steps, [3, 4], program.TensorBytes - 1));
    }

    [Fact]
    public void BincountRejectsNegativeOrUnboundedIndicesBeforeWritingTheDestination()
    {
        var op = new Histogram(HistogramMethod.Counts, [3]);
        byte[] destination = I(11, 12, 13);
        foreach (long value in new[] {-1L, 3, long.MaxValue})
        {
            Assert.Throws<InvalidDataException>(() => ManagedArithmetic.Run(op, [new(ScalarType.Int64, [2])],
                [I(1, value)], new(ScalarType.Int64, [3]), destination, default));
            Assert.Equal(I(11, 12, 13), destination);
        }
        byte[] weighted = new byte[3 * sizeof(float)];
        ManagedArithmetic.Run(new Histogram(HistogramMethod.Counts, [3], weighted: true),
            [new(ScalarType.Int64, [3]), new(ScalarType.Float32, [3])], [I(2, 0, 2), F(.25f, 3f, .5f)],
            new(ScalarType.Float32, [3]), weighted, default);
        Assert.Equal(F(3, 0, .75f), weighted);
    }

    [Fact]
    public void AutomaticRangesRejectDegenerateOrNonFiniteEdgesAndPreserveSymmetry()
    {
        TensorSpec shape = new(ScalarType.Float32, [3]);
        TensorSpec output = new(ScalarType.Float32, [3]);
        byte[] destination = new byte[output.Bytes];
        var edges = new Histogram(HistogramMethod.Uniform, [2], edgeAxis: 0);
        ManagedArithmetic.Run(edges, [shape], [F(-3, -3, -3)], output, destination, default);
        Assert.Equal(F(-3.5f, -3f, -2.5f), destination);
        foreach (var values in new[] { F(0, 0, float.NaN), F(float.MinValue, 0, float.MaxValue) })
            Assert.Throws<InvalidDataException>(() => ManagedArithmetic.Run(edges, [shape], [values], output, destination, default));
        var given = new Histogram(HistogramMethod.Explicit, [2], edgeAxis: 0);
        foreach (var values in new[] { F(0, 0, 2), F(0, 2, 1), F(0, float.NaN, 1) })
            Assert.Throws<InvalidDataException>(() => ManagedArithmetic.Run(given, [shape, shape],
                [F(-1, 0, 1), values], output, destination, default));
        Assert.Throws<InvalidDataException>(() => new Histogram(HistogramMethod.Uniform, [8192, 8192], true));
        Assert.Throws<InvalidDataException>(() => new Histogram(HistogramMethod.Uniform, [0]));
        Assert.Throws<InvalidDataException>(() => new Histogram(HistogramMethod.Counts, [16], density: true));
    }
}
