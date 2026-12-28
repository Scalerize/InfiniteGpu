using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.Delegation;
using Xunit;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class QuantizationSearchTests
{
    private static byte[] Bytes(params float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();

    [Fact]
    public void AdjacentProjectionsShareTheSearchOnlyWhenBoundToTheSameCall()
    {
        var upper = new QuantizationSearch(26, 32, .75, 2, false);
        var lower = new QuantizationSearch(26, 32, .75, 2, true);
        var input = new TensorSpec(ScalarType.Float32, [27]);
        var values = Bytes([-8, 8, .. Enumerable.Range(0, 24).Select(i => i % 2 == 0 ? -1.5f : 1.5f), float.NaN]);
        var pair = new Region([input], [new(upper, [0]), new(lower, [0])], [1, 2], 4096);
        var restored = PortableRegionGraph.Read(PortableRegionGraph.Compile(pair));
        Assert.Equal(upper, restored.Steps[0].Operation);
        Assert.Equal(lower, restored.Steps[1].Operation);
        Assert.Equal(upper.Work, RegionWork.Estimate(restored));
        var both = RegionRuntime.ManagedOnly.Execute(restored, [values], default, default).Tensors;
        Assert.Equal(Bytes(6), both[0]);
        Assert.Equal(Bytes(-6), both[1]);

        foreach (var single in new[] { upper, lower })
        {
            var isolated = new Region([input], [new(single, [0])], [1], 4096);
            var expected = RegionRuntime.ManagedOnly.Execute(isolated, [values], default, default).Tensors[0];
            Assert.Equal(expected, both[single.Minimum ? 1 : 0]);
        }
        var separate = new Region([input, input], [new(upper, [0]), new(lower, [1])], [2, 3], 4096);
        Assert.Equal(2 * upper.Work, RegionWork.Estimate(separate));
        var split = RegionRuntime.ManagedOnly.Execute(separate, [values, new byte[108]], default, default).Tensors;
        Assert.Equal(Bytes(6), split[0]);
        Assert.Equal(Bytes(0), split[1]);
        Assert.False(upper.PairsWith(new(26, 32, .5, 2, true)));
        Assert.False(upper.PairsWith(new(25, 32, .75, 2, true)));
        Assert.False(upper.PairsWith(new(26, 32, .75, 4, true)));
        Assert.False(upper.PairsWith(new(26, 16, .75, 2, true)));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(8)]
    public void VectorizedLossPreservesHalfRoundingAndScalarAccumulation(int bits)
    {
        foreach (int length in new[] { 1, 7, 8, 16, 17, 26, 65, 4099 })
        {
            var search = new QuantizationSearch(length, 32, .625, bits, false);
            var input = Bytes([.. Enumerable.Range(0, length).Select(i => (i * 11 % 31 - 13) / 8.0f)]);
            var scalar = QuantizationBounds.Find(search, input, default, vectors: false);
            Assert.Equal(scalar, QuantizationBounds.Find(search, input, default));
        }
    }

    [Fact]
    public void RejectsUnboundedSearchInvalidRangesAndAStalledStep()
    {
        Assert.Throws<InvalidDataException>(() => new QuantizationSearch(1, 0, 0, 4, false));
        Assert.Throws<InvalidDataException>(() => new QuantizationSearch(1, 2, double.NaN, 4, false));
        Assert.Throws<InvalidDataException>(() => new QuantizationSearch(1, 2, .5, 32, false));
        Assert.Throws<InvalidDataException>(() => new QuantizationSearch(1 << 20, 8192, .5, 4, false));
        var q = new QuantizationSearch(2, 8, .75, 4, false);
        Assert.Throws<InvalidDataException>(() => QuantizationBounds.Shape(q, [new(ScalarType.Float32, [1])]));
        Assert.Throws<InvalidDataException>(() => QuantizationBounds.Find(q, Bytes(1), default));
        Assert.Throws<InvalidDataException>(() => QuantizationBounds.Find(q, Bytes(1, float.NaN), default));
        Assert.Throws<InvalidDataException>(() => QuantizationBounds.Find(q, Bytes(1, float.PositiveInfinity), default));
        Assert.Throws<InvalidDataException>(() => QuantizationBounds.Find(q, Bytes(1, 65505), default));
        Assert.Throws<InvalidDataException>(() => QuantizationBounds.Find(q, Bytes(1, MathF.BitIncrement(1)), default));
        Assert.Throws<OperationCanceledException>(() => QuantizationBounds.Find(q, Bytes(1, 2), new(true)));
    }
}
