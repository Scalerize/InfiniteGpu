using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using Xunit;

namespace InfiniteGPU.RuntimeTests;

// Inputs and FP32 products stay on an exact binary grid. These oracles use
// scalar indexing, independent of the production kernel's tile and SIMD width.
public sealed class ManagedProductTests
{
    private static byte[] Floats(float[] x) => MemoryMarshal.AsBytes(x.AsSpan()).ToArray();

    private static byte[] Encode(float[] values, bool half)
    {
        ushort[] bits = new ushort[values.Length];
        for (int i = 0; i < bits.Length; ++i)
        {
            bits[i] = half ? BitConverter.HalfToUInt16Bits((Half)values[i])
                : (ushort)(BitConverter.SingleToUInt32Bits(values[i]) >> 16);
            float back = half ? (float)BitConverter.UInt16BitsToHalf(bits[i])
                : BitConverter.UInt32BitsToSingle((uint)bits[i] << 16);
            if (back != values[i]) throw new InvalidDataException("Test data escaped its exact binary grid.");
        }
        return MemoryMarshal.AsBytes(bits.AsSpan()).ToArray();
    }

    // The grouped contract rounds once, after the dot product and both scales.
    // At K=128 some exact sums fall halfway between two BF16 values. Compare
    // the discarded bits directly instead of using the kernel's rounding bias.
    private static byte[] ExpectedBFloat(float[] values)
    {
        ushort[] result = new ushort[values.Length];
        for (int i = 0; i < values.Length; ++i)
        {
            if (!float.IsFinite(values[i])) throw new InvalidDataException("Expected a finite reference product.");
            uint bits = BitConverter.SingleToUInt32Bits(values[i]);
            uint kept = bits >> 16, discarded = bits & 0xffffu;
            if (discarded > 0x8000u || discarded == 0x8000u && (kept & 1u) != 0) ++kept;
            result[i] = checked((ushort)kept);
        }
        return MemoryMarshal.AsBytes(result.AsSpan()).ToArray();
    }

    [Theory]
    [InlineData(1, 64, 16, false)]
    [InlineData(1, 512, 128, false)]
    [InlineData(1, 4096, 80, false)]
    [InlineData(1, 4112, 48, false)]
    [InlineData(8, 256, 64, false)]
    [InlineData(16, 128, 80, true)]
    public void ScaledProductsRespectThePanelAndTheGroup(int m, int k, int n, bool grouped)
    {
        int groups = grouped ? 2 : 1;
        var op = new MatrixRoutine(grouped ? MatrixFunction.GroupedFloat8 : MatrixFunction.ScaledFloat8);
        TensorSpec[] shapes = [
            new(ScalarType.Float8E4M3FN, grouped ? [groups,m,k] : [m,k]),
            new(ScalarType.Float8E4M3FN, grouped ? [groups,k,n] : [k,n]),
            new(ScalarType.Float32, grouped ? [groups,m] : [1]),
            new(ScalarType.Float32, grouped ? [groups,n] : [1])];
        byte[] codes = [0x38, 0x30, 0xb8, 0xb0, 0x3c];
        float[] values = [1, .5f, -1, -.5f, 1.5f];
        byte[] a = new byte[groups*m*k], b = new byte[groups*k*n];
        float[] left = new float[grouped ? m*groups : 1], right = new float[grouped ? n*groups : 1];
        for (int i = 0; i < left.Length; ++i) left[i] = i % 2 == 0 ? .5f : 1;
        for (int j = 0; j < right.Length; ++j) right[j] = j % 3 == 0 ? 1 : .5f;
        for (int i = 0; i < a.Length; ++i) a[i] = codes[i % codes.Length];
        for (int j = 0; j < b.Length; ++j) b[j] = codes[(j * 3 + j / n) % codes.Length];
        float[] expected = new float[groups*m*n];
        for (int g = 0; g < groups; ++g)
        for (int i = 0; i < m; ++i)
        for (int j = 0; j < n; ++j)
        {
            float sum = 0;
            for (int t = 0; t < k; ++t)
            {
                int row = (g*m + i)*k + t, col = (g*k + t)*n + j;
                sum += values[row % values.Length] * values[(col * 3 + col / n) % values.Length];
            }
            expected[(g*m + i)*n + j] = sum * left[grouped ? g*m + i : 0] * right[grouped ? g*n + j : 0];
        }
        ManagedLaneTests.Check($"e4m3-{groups}-{m}-{k}-{n}", op, shapes,
            [a, b, Floats(left), Floats(right)], grouped ? ExpectedBFloat(expected) : Floats(expected));
    }

    [Theory]
    [InlineData(1, 64, 64, false, false)]
    [InlineData(1, 512, 128, false, true)]
    [InlineData(8, 512, 64, false, false)]
    [InlineData(1, 512, 128, true, false)]
    [InlineData(8, 512, 64, true, true)]
    public void MixedProductsReuseEachDecodedColumn(int m, int k, int n, bool half, bool nibble)
    {
        var op = new MatrixRoutine(MatrixFunction.MixedProduct);
        var type = half ? ScalarType.Float16 : ScalarType.BFloat16;
        int interleave = nibble ? 4 : 2;
        TensorSpec[] shapes = [new(type, [m,k]), new(ScalarType.UInt8, [k,n * 2 / interleave]), new(type, [n])];
        byte[] compressed = new byte[shapes[1].Bytes];
        float[] x = new float[m*k], scales = new float[n], expected = new float[m*n];
        for (int i = 0; i < x.Length; ++i) x[i] = (i & 63) == i / k ? (i % 3 == 0 ? 1 : -1) : 0;
        for (int j = 0; j < n; ++j)
        {
            scales[j] = (j & 1) == 0 ? .5f : 1f;
            int code = j % 15 - 7;
            int offset = j / interleave * k * 2 + j % interleave * (128 / interleave);
            for (int t = 0; t < k; t += 64)
                compressed.AsSpan(offset + t * 2, 128 / interleave).Fill((byte)(nibble ? (code + 8) * 17 : code + 128));
            for (int i = 0; i < m; ++i)
            for (int t = 0; t < k; ++t)
                expected[i*n + j] += x[i*k + t] * scales[j] * code;
        }
        ManagedLaneTests.Check($"mixed-{type}-{interleave}-{m}-{k}-{n}", op, shapes,
            [Encode(x, half), compressed, Encode(scales, half)], Encode(expected, half));
    }

    [Theory]
    [InlineData(1, 32, true)]
    [InlineData(1, 128, false)]
    [InlineData(8, 256, false)]
    [InlineData(8, 384, true)]
    public void Int4ProductsUseTheProducerOrderAndSignedOffsets(int m, int block, bool split)
    {
        const int n = 64;
        int k = block * 2;
        var op = new MatrixRoutine(split ? MatrixFunction.WeightInt4Split : MatrixFunction.WeightInt4) { Split = block };
        TensorSpec x = new(ScalarType.Float32, [m,k]);
        TensorSpec[] shapes = split ?
            [x, new(ScalarType.Int32, [n,k/8]), new(ScalarType.Float32, [2,n]), new(ScalarType.Int8, [2,n])] :
            [x, new(ScalarType.UInt8, [n,k/2]), new(ScalarType.Float32, [2,n,2])];
        byte[] packed = new byte[k*n/2], centers = new byte[n*2];
        float[] input = new float[m*k], expected = new float[m*n], parameters = new float[split ? 2*n : 4*n];
        for (int i = 0; i < input.Length; ++i) input[i] = (i % 7 - 3) * .5f;
        for (int j = 0; j < n; ++j)
        for (int t = 0; t < k; ++t)
        {
            int code = (j * 3 + t * 7) & 15, key = t / block * n + j;
            int shift = (t & 1) == (split ? 0 : 1) ? 0 : 4;
            packed[(j*k+t)/2] |= (byte)(code << shift);
            float scale = (key & 1) == 0 ? 1f : .5f;
            int center = split ? key % 19 - 3 : 8;
            float zero = split ? 0 : (key % 11 - 5) * .25f;
            centers[key] = unchecked((byte)center);
            parameters[split ? key : key*2] = scale;
            if (!split) parameters[key*2+1] = zero;
            for (int i = 0; i < m; ++i)
                expected[i*n+j] += input[i*k+t] * ((code - center) * scale + zero);
        }
        ReadOnlyMemory<byte>[] data = split ? [Floats(input), packed, Floats(parameters), centers]
            : [Floats(input), packed, Floats(parameters)];
        ManagedLaneTests.Check($"int4-{split}-{m}-{block}-{n}", op, shapes, data, Floats(expected));
    }

    [Theory]
    [InlineData(4096, 64)]
    [InlineData(4112, 32)]
    [InlineData(8192, 32)]
    [InlineData(8208, 16)]
    [InlineData(16384, 16)]
    [InlineData(16400, 8)]
    [InlineData(65536, 8)]
    public void WorkspaceIncludesOneRowAndEachDecodedColumn(int k, int columns)
    {
        MatrixLayout layout = new(new(MatrixFunction.ScaledFloat8),
            [new(ScalarType.Float8E4M3FN, [2,k]), new(ScalarType.Float8E4M3FN, [k,128]),
             new(ScalarType.Float32, [1]), new(ScalarType.Float32, [1])]);
        Assert.Equal(columns, layout.DecodedColumns);
        Assert.Equal((long)(columns + 1) * k * sizeof(float), layout.Workspace);
    }

    [Theory]
    [InlineData(ScalarType.Float8E4M3FN, false, 4096)]
    [InlineData(ScalarType.Float8E4M3FN, false, 4112)]
    [InlineData(ScalarType.Float16, false, 512)]
    [InlineData(ScalarType.Float16, true, 512)]
    [InlineData(ScalarType.BFloat16, false, 512)]
    [InlineData(ScalarType.BFloat16, true, 512)]
    public void SingleRowReusesOneColumnAndMatchesTheFullPanel(ScalarType type, bool nibble, int k)
    {
        bool scaled = type == ScalarType.Float8E4M3FN;
        int n = scaled ? 80 : 128;
        var op = new MatrixRoutine(scaled ? MatrixFunction.ScaledFloat8 : MatrixFunction.MixedProduct);
        TensorSpec[] shapes = scaled
            ? [new(type, [1,k]), new(type, [k,n]), new(ScalarType.Float32, [1]), new(ScalarType.Float32, [1])]
            : [new(type, [1,k]), new(ScalarType.UInt8, [k,nibble ? n / 2 : n]), new(type, [n])];
        var row = new byte[shapes[0].Bytes];
        var weights = new byte[shapes[1].Bytes];
        // Vary exponent, sign and reduction index so any change in the order
        // of a floating-point sum can affect its last bits, even at a tile edge.
        static byte Code(int i) => (byte)(((i * 13 + 19) % 127) | ((i & 1) << 7));
        ushort Narrow(float value) => type == ScalarType.Float16 ? BitConverter.HalfToUInt16Bits((Half)value)
            : (ushort)(BitConverter.SingleToUInt32Bits(value) >> 16);
        var factors = new ushort[n];
        for (int j = 0; j < n; ++j) factors[j] = Narrow((j % 17 + 1) / 997f);
        for (int i = 0; i < k; ++i)
        {
            if (scaled) row[i] = Code(i);
            else MemoryMarshal.Cast<byte, ushort>(row.AsSpan())[i] = Narrow((i % 31 - 15) / 19f);
        }
        for (int i = 0; i < weights.Length; ++i)
            weights[i] = scaled ? Code(i + i / n) : (byte)((i * 43 + i / 64) % 251);
        ReadOnlyMemory<byte>[] data = scaled ? [row, weights, Floats([.1f]), Floats([.3f])]
            : [row, weights, MemoryMarshal.AsBytes(factors.AsSpan()).ToArray()];

        var one = new MatrixLayout(op, shapes);
        Assert.Equal(1, one.DecodedColumns);
        long scratch = type == ScalarType.Float16 ? 64 * sizeof(ushort) : 0;
        Assert.Equal(2L * k * sizeof(float) + scratch, one.Workspace);
        var actual = new byte[one.Output.Bytes];
        ManagedLinearAlgebra.Run(op, shapes, data, one.Output, actual, default);

        shapes[0] = new(type, [2,k]);
        data[0] = row.Concat(row).ToArray();
        var panel = new MatrixLayout(op, shapes);
        Assert.True(panel.DecodedColumns > 1);
        var expected = new byte[panel.Output.Bytes];
        ManagedLinearAlgebra.Run(op, shapes, data, panel.Output, expected, default);
        Assert.Equal(actual, expected[..actual.Length]);
        Assert.Equal(actual, expected[actual.Length..]);
    }
}
