using System.Runtime.InteropServices;
using CommunityToolkit.HighPerformance;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using Xunit;

namespace InfiniteGPU.RuntimeTests;

public sealed class ByteDotTests
{
    [Fact]
    public void ReductionRetainsSignAndUnalignedTails()
    {
        byte[] raw = new byte[32774];
        new Random(531).NextBytes(raw);
        foreach (int k in Enumerable.Range(1, 135).Concat([16383, 16384, 16385, 32769]))
        {
            var row = raw.AsSpan(3, k);
            int signed = 0, unsigned = 0;
            foreach (byte value in row)
            {
                signed += unchecked((sbyte)value);
                unsigned += value;
            }
            Assert.Equal(signed, ByteReduction.Sum(row, true, default));
            Assert.Equal(unsigned, ByteReduction.Sum(row, false, default));
        }
        Assert.Throws<OperationCanceledException>(() => ByteReduction.Sum(raw, true, new(true)));
    }

    [Fact]
    public void ShiftAndBothZeroPointsCancelForEveryTail()
    {
        foreach (int k in Enumerable.Range(1, 133).Concat([511, 4099, int.MaxValue / (256 * 255)]))
            Product(3, k, 5, (k % 4) switch { 0 => -128, 1 => 127, 2 => -1, _ => 0 }, false);
    }

    [Theory]
    [InlineData(1, 4096, 80)]
    [InlineData(8, 256, 256)]
    [InlineData(8, 1539, 64)]
    public void MeasuredShapesMatchIndependentCenteredProducts(int m, int k, int n) => Product(m, k, n, -13, true);

    private static void Product(int m, int k, int n, int zero, bool measure)
    {
        var op = new MatrixRoutine(MatrixFunction.DynamicInt8);
        TensorSpec[] inputs =
        [
            new(ScalarType.Float32, [m, k]), new(ScalarType.Int8, [n, k]),
            new(ScalarType.Int32, [n]), new(ScalarType.Float32, [n]),
            new(ScalarType.Float32, []), new(ScalarType.Int32, [])
        ];
        var shape = new MatrixLayout(op, inputs);
        var x = new float[m * k];
        for (int i = 0; i < x.Length; ++i) x[i] = ((i * 181 + 109) % 521 - 300) / 8f;
        x[0] = -255;
        x[^1] = 411;
        var packed = new byte[n * k + 1];
        var codes = packed.AsSpan(1).Cast<byte, sbyte>();
        var bias = new float[n];
        var sums = new int[n];
        for (int col = 0; col < n; ++col)
        {
            bias[col] = col / 4f;
            for (int j = 0; j < k; ++j)
            {
                // Both legal PMADDUBSW boundaries and a single extreme in
                // the trailing byte. No pair can overflow a signed short.
                int w = (col % 5) switch
                {
                    0 => 64,
                    1 => -64,
                    2 => j == k - 1 ? -128 : 7,
                    3 => j == k - 1 ? 127 : -11,
                    _ => (j * 17 + col * 37) % 129 - 64
                };
                sums[col] += w - zero;
                codes[col * k + j] = (sbyte)w;
            }
        }
        ReadOnlyMemory<byte>[] data =
        [
            MemoryMarshal.AsBytes(x.AsSpan()).ToArray(), packed.AsMemory(1),
            MemoryMarshal.AsBytes(sums.AsSpan()).ToArray(), MemoryMarshal.AsBytes(bias.AsSpan()).ToArray(),
            BitConverter.GetBytes(0.125f), BitConverter.GetBytes(zero)
        ];
        byte[] reference = new byte[shape.Output.Bytes];
        ManagedLinearAlgebra.ByteWeightProduct(shape, data, reference, default, vectorize: false);
        if (measure) ManagedLaneTests.Check($"u8-s8-{m}-{k}-{n}", op, inputs, data, reference);
        else
        {
            byte[] result = new byte[reference.Length];
            ManagedLinearAlgebra.ByteWeightProduct(shape, data, result, default);
            Assert.Equal(reference, result);
        }
    }
}
