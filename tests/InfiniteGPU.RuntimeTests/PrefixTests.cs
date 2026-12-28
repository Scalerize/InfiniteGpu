using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Xunit;
using Xunit.Abstractions;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class PrefixTests(ITestOutputHelper log)
{
    private static readonly TensorSpec Matrix = new(ScalarType.Float32, [2, 5]);
    private static readonly RegionRuntime Cpu = new([OrtRegionBackend.Cpu(1)]);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ScanRetainsTheLastEqualValueAndNaNOnAnOddAxis(bool minimum)
    {
        CumulativeExtremum values = new(-1, minimum);
        var indices = values with { Indices = true };
        Region pair = new([Matrix], [new(values, [0]), new(indices, [0])], [1, 2], 4096);
        Assert.True(pair.SharesPrefix(1));
        Assert.False(indices.Follows(values with { Minimum = !minimum }));
        Assert.Equal(1316, pair.TensorBytes);
        Assert.Equal(320, RegionWork.Estimate(pair));
        Assert.Throws<InvalidDataException>(() => new Region([Matrix], pair.Steps, [1, 2], 1315));

        float s = minimum ? -1 : 1, nan = float.NaN;
        float[] sample = [s, s, 2 * s, nan, nan, -4 * s, -3 * s, -2 * s, 0, -0f];
        byte[][] data = [MemoryMarshal.AsBytes(sample.AsSpan()).ToArray()];
        var actual = Cpu.Execute(pair, data, default, default).Tensors;
        Assert.Equal(new long[] { 0, 1, 2, 3, 4, 0, 1, 2, 3, 4 }, MemoryMarshal.Cast<byte, long>(actual[1]).ToArray());
        Assert.Equal(MemoryMarshal.AsBytes(sample.AsSpan()).ToArray(), actual[0]);
        for (int i = 0; i < 2; ++i)
        {
            var single = new Region([Matrix], [pair.Steps[i]], [1], 4096);
            Assert.Equal(actual[i], Assert.Single(Cpu.Execute(single, data, default, default).Tensors));
            StrictGpuOracle.VerifyIfRequested(log, single, data, [actual[i]]);
        }
    }

    [Fact]
    public void PrefixAndItsAdjointCheckTheShapeBudgetAndCoordinateRange()
    {
        CumulativeExtremum op = new(0, false);
        Assert.Throws<InvalidDataException>(() => new PrefixLayout(op with { Axis = -3 }, Matrix));
        Assert.Throws<InvalidDataException>(() => new PrefixLayout(op, new(ScalarType.Int64, [2])));
        Assert.Throws<NotSupportedException>(() => new PrefixLayout(op, new(ScalarType.Float32, [1 << 14])));
        var positions = new TensorSpec(ScalarType.Int64, [2, 5]);
        var signature = AtenOperations.Resolve("cummaxmin_backward", "")!;
        var arguments = new AtenArguments(new AtenInteger("dim", 1));
        var target = AtenOperations.BindCall(signature, [Matrix, Matrix, positions], arguments);
        Assert.IsType<GatherAdjoint>(target.Operation);
        var source = new TensorSpec(ScalarType.Float32, [2, 6]);
        Assert.Throws<InvalidDataException>(() =>
            AtenOperations.BindCall(signature, [Matrix, source, positions], arguments));
        Region derivative = new([Matrix, Matrix, positions], [new(target.Operation, [0, 1, 2])], [3], 4096);
        byte[] bad = new byte[positions.Bytes];
        BitConverter.GetBytes(5L).CopyTo(bad, 0);
        Assert.Throws<InvalidDataException>(() =>
            derivative.ValidateIndexedInputs([new byte[40], new byte[40], bad], default));
    }
}
