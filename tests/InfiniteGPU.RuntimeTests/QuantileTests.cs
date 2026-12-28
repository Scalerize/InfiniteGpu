using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Xunit;
using Xunit.Abstractions;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class QuantileTests(ITestOutputHelper log)
{
    private static readonly TensorSpec Matrix = new(ScalarType.Float32, [2, 4]);
    private static readonly TensorSpec Probabilities = new(ScalarType.Float32, [3]);
    private static readonly TensorQuantile Op = new(-1, true, false, QuantileInterpolation.Linear);
    private static readonly RegionRuntime Cpu = new([OrtRegionBackend.Cpu(1)]);
    private static readonly byte[] Samples = Raw(6, 0, 4, 2, 8, 14, 12, 10);
    private static byte[] Raw(params float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();

    [Fact]
    public void QueryOrderLeadingAxisAndRetainedDimensionsArePreserved()
    {
        var layout = new QuantileLayout(Op, Matrix, Probabilities);
        Assert.Equal(940, layout.Workspace);
        Region region = new([Matrix, Probabilities], [new(Op, [0, 1])], [2], 1008);
        Assert.Equal(1008, region.TensorBytes);
        Assert.Equal(244, RegionWork.Estimate(region));
        Assert.Equal(new long[] { 3, 2, 1 }, region.Values[2].Dimensions.ToArray());
        Assert.Throws<InvalidDataException>(() => new Region([Matrix, Probabilities], region.Steps, [2], 1007));
        byte[][] data = [Samples, Raw(1, .25f, 0)];
        var expected = Raw(6, 14, 1.5f, 9.5f, 0, 8);
        Assert.Equal(expected, Assert.Single(Cpu.Execute(region, data, default, default).Tensors));
        StrictGpuOracle.VerifyIfRequested(log, region, data, [expected]);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void FlatteningDistinguishesScalarAndSingletonVectorQueries(bool scalar, bool keep)
    {
        var op = new TensorQuantile(null, keep, true, QuantileInterpolation.Midpoint);
        Region region = new([Matrix, new(ScalarType.Float32, scalar ? [] : [1])],
            [new(op, [0, 1])], [2], 4096);
        Assert.Equal((scalar ? 0 : 1) + (keep ? 2 : 0), region.Values[2].Dimensions.Length);
        Assert.Equal(Raw(7), Assert.Single(Cpu.Execute(region, [Samples, Raw(.5f)], default, default).Tensors));
    }

    [Fact]
    public void RejectsUnvalidatedCoordinatesNonFiniteProbabilitiesAndUnsupportedShapes()
    {
        Region region = new([Matrix, Probabilities], [new(Op, [0, 1])], [2], 4096);
        foreach (var values in new[] { Raw(-.1f, 1, 0), Raw(0, 1, 1.01f), Raw(1, float.NaN, 0),
                     Raw(1, 0, float.PositiveInfinity), Raw(.5f) })
            Assert.Throws<InvalidDataException>(() => region.ValidateIndexedInputs([Samples, values], default));
        Assert.Throws<OperationCanceledException>(() =>
            region.ValidateIndexedInputs([Samples, Raw(1, 0, .5f)], new(true)));
        Assert.Throws<NotSupportedException>(() => new Region([Matrix, Probabilities],
            [new(new TensorOperation(OperationKind.Identity), [1]), new(Op, [0, 2])], [3], 4096));
        Assert.Throws<NotSupportedException>(() =>
            new QuantileLayout(Op, new(ScalarType.Float32, [(1 << 24) + 1]), Probabilities));
        Assert.Throws<InvalidDataException>(() => new QuantileLayout(Op, Matrix, Matrix));
        Assert.Throws<InvalidDataException>(() =>
            new QuantileLayout(Op, Matrix, new(ScalarType.Int64, [])));
        Assert.Throws<InvalidDataException>(() =>
            new QuantileLayout(new(2, false, true, QuantileInterpolation.Nearest), Matrix, Probabilities));
        var schema = AtenOperations.Resolve("quantile", "scalar")!;
        Assert.Throws<InvalidDataException>(() => AtenOperations.BindCall(schema, [Matrix],
            new(new AtenNumber("q", 1.00000000001))));
        Assert.Throws<InvalidDataException>(() => AtenOperations.BindCall(schema, [Matrix],
            new(new AtenNumber("q", .5), new AtenText("interpolation", "unsupported"))));
    }
}
