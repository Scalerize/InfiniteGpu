using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using Xunit;
using Xunit.Abstractions;

namespace InfiniteGPU.RuntimeTests;

public sealed class ManagedShapeKernelTests(ITestOutputHelper log)
{
    private static TensorSpec F(params long[] shape) => new(ScalarType.Float32, shape);
    private static TensorSpec I(params long[] shape) => new(ScalarType.Int64, shape);
    private static byte[] Bytes<T>(T[] data) where T : unmanaged => MemoryMarshal.AsBytes(data.AsSpan()).ToArray();

    [Fact]
    public void IsCloseAndLogitMatchTheScalarRulesAcrossLanesAndBroadcasts()
    {
        float[] values = [0, -0f, .5f, 1, -1, float.NaN, float.PositiveInfinity, float.NegativeInfinity,
            float.MaxValue, MathF.BitDecrement(.75f), .125f, float.Epsilon];
        foreach (int length in new[] {1, 7, 17, 33, 71, 16389})
        {
            float[] a = [.. Enumerable.Range(0, length).Select(i => values[i % values.Length])];
            float[] b = [.. Enumerable.Range(0, length).Select(i => values[(i % 5 == 0 ? i + 1 : i) % values.Length])];
            var left = Bytes(a);
            var right = Bytes(b);
            foreach (bool equalNaN in new[] {true, false})
            foreach (int width in new[] {1, length})
            foreach (float tolerance in new[] { 0, .125f, float.MaxValue })
            {
                var op = new SpecialArithmetic(OperationKind.IsClose,
                    relativeTolerance: tolerance, absoluteTolerance: 0, equalNaN: equalNaN);
                var result = new byte[length];
                ManagedArithmetic.Run(op, [F(length), F(width)], [left, right.AsMemory(0, width * sizeof(float))],
                    new(ScalarType.Bool, [length]), result, default);
                byte[] expected = [.. a.Select((x, i) => ManagedArithmetic.Close(x, b[i % width], op) ? (byte)1 : (byte)0)];
                Assert.Equal(expected, result);
            }
            foreach (float epsilon in new[] {-1f, 0, .125f})
            {
                var op = new SpecialArithmetic(OperationKind.LogitGradient, epsilon: epsilon);
                var output = new byte[left.Length];
                ManagedArithmetic.Run(op, [F(length), F(length)], [left, right], F(length), output, default);
                var actual = MemoryMarshal.Cast<byte, float>(output);
                for (int i = 0; i < length; ++i)
                {
                    float expected = ManagedArithmetic.Evaluate(op, a[i], b[i]);
                    if (float.IsNaN(expected)) Assert.True(float.IsNaN(actual[i]));
                    else Assert.Equal(BitConverter.SingleToUInt32Bits(expected), BitConverter.SingleToUInt32Bits(actual[i]));
                }
            }
        }
    }

    [Fact]
    public void DrawsUseAllSignificantBitsAndRejectInvalidWordsAtBothEnds()
    {
        const long unit = SampleTransform.WideResolution;
        foreach (int length in new[] {1, 4, 9, 17, 4099})
        {
            long[] boundary = [0, 1, unit / 2 - 1, unit / 2, unit / 2 + 1, unit - 2, unit - 1];
            long[] words = [.. Enumerable.Range(0, length).Select(i => boundary[i % boundary.Length])];
            byte[] data = Bytes(words), result = new byte[length * sizeof(float)];
            foreach (float p in new[] {0, 1, .5f, .125f, float.Epsilon, MathF.BitDecrement(1f)})
            {
                var sample = new SampleTransform(SampleLaw.Bernoulli, SampleInputs.Like, ScalarType.Float32, p, 0);
                ManagedArithmetic.Run(sample, [F(length), I(length)], [new byte[result.Length], data], F(length), result, default);
                float[] expected = [.. words.Select(x => x * (1d / unit) < p ? 1f : 0f)];
                Assert.Equal(Bytes(expected), result);
                foreach (int i in new[] {0, length - 1})
                {
                    var invalid = (long[])words.Clone();
                    invalid[i] = i == 0 ? -1 : unit;
                    Assert.Throws<InvalidDataException>(() => ManagedArithmetic.Run(sample,
                        [F(length), I(length)], [new byte[result.Length], Bytes(invalid)], F(length), result, default));
                }
            }
            foreach (var type in new[] {ScalarType.Int64, ScalarType.Float32})
            {
                int[] raw = [.. words.Select(x => (int)(x % SampleTransform.Resolution))];
                var op = new SampleTransform(SampleLaw.Integer, SampleInputs.Fixed, type, -5, 11);
                var output = new TensorSpec(type, [length]);
                var encoded = new byte[output.Bytes];
                TensorSpec[] input = [new(ScalarType.Int32, [length])];
                ManagedArithmetic.Run(op, input, [Bytes(raw)], output, encoded, default);
                int[] expected = [.. raw.Select(x => -5 + (x & 15))];
                Assert.Equal(type == ScalarType.Int64 ? Bytes(Array.ConvertAll(expected, x => (long)x)) :
                    Bytes(Array.ConvertAll(expected, x => (float)x)), encoded);
                raw[length / 2] = SampleTransform.Resolution;
                Assert.Throws<InvalidDataException>(() => ManagedArithmetic.Run(op, input, [Bytes(raw)], output, encoded, default));
            }
        }
    }

    [Fact]
    public void ExtremaKeepNaNPayloadsAndTheFirstSignedZeroWhileBroadcastsKeepOddWidths()
    {
        foreach (int width in new[] {1, 7, 19, 257, 16387})
        {
            int rows = width > 10000 ? 3 : 37;
            float[] data = [.. Enumerable.Range(0, rows * width)
                .Select(i => ((i % width) % 4) switch
                {
                    0 => i < width ? -0f : 0f,
                    1 => BitConverter.UInt32BitsToSingle(0x7fc00000 + (uint)i),
                    _ => (float)(i % 17 - 8)
                })];
            var encoded = Bytes(data);
            byte[] lengths = BitConverter.GetBytes((long)rows);
            foreach (var method in new[] { SegmentMethod.Maximum, SegmentMethod.Minimum })
            {
                var output = new byte[width * sizeof(float)];
                ManagedArithmetic.Run(new SegmentReduction(method), [F(rows, width), I(1)], [encoded, lengths],
                    F(1, width), output, default);
                float[] expected = data[..width];
                for (int i = width; i < data.Length; ++i)
                    if (float.IsNaN(data[i]) || (method == SegmentMethod.Maximum ?
                        data[i] > expected[i % width] : data[i] < expected[i % width])) expected[i % width] = data[i];
                Assert.Equal(Bytes(expected), output);
            }
            var seed = encoded[..(width * 4)];
            var result = new byte[encoded.Length];
            ManagedArithmetic.Run(new SegmentReduction(SegmentMethod.Sum, gradient: true),
                [F(1, width), F(1, width), F(rows, width), I(1)], [seed, seed, encoded, lengths],
                F(rows, width), result, default);
            for (int i = 0; i < rows; ++i) Assert.True(seed.AsSpan().SequenceEqual(result.AsSpan(i * seed.Length, seed.Length)));
        }
    }

    [Fact]
    public void DensityPreservesDivisionOrderAndInvalidIndicesDoNotTouchCounts()
    {
        const int columns = 16387;
        float[] points = [0, 1, 2, 1, 2, 3, 4, columns];
        byte[] edges = Bytes(Enumerable.Range(0, columns + 1).Select(i => (float)i).ToArray());
        var op = new Histogram(HistogramMethod.Explicit, [2, columns], true, density: true);
        byte[] result = new byte[columns * 8];
        ManagedArithmetic.Run(op, [F(4,2), F(3), F(columns + 1)], [Bytes(points), Bytes(new float[]{0,2,5}), edges],
            F(2, columns), result, default);
        var expected = new float[columns * 2];
        expected[1] = .25f / 2;
        expected[columns + 1] = expected[columns + 3] = expected[^1] = .25f / 3;
        Assert.Equal(Bytes(expected), result);
        var counts = new Histogram(HistogramMethod.Counts, [2]);
        var destination = new byte[16];
        Array.Fill(destination, (byte)173);
        foreach (int index in new[] {0, 4095, 4096, columns - 1})
        {
            var invalid = new long[columns];
            invalid[index] = index % 2 == 0 ? long.MaxValue : -1;
            Assert.Throws<InvalidDataException>(() => ManagedArithmetic.Run(counts, [I(columns)], [Bytes(invalid)],
                I(2), destination, default));
            Assert.True(destination.AsSpan().IndexOfAnyExcept((byte)173) < 0);
        }
    }

    [Fact]
    public void CompareDenseKernelsWithScalarReferences()
    {
        const int length = 16387;
        float[] p = [.. Enumerable.Range(0, length).Select(i => (i % 257) / 256f)];
        float[] q = [.. Enumerable.Range(0, length).Select(i => i % 2 == 0 ? p[i] : p[i] + .25f)];
        byte[] left = Bytes(p), right = Bytes(q);
        var approx = new SpecialArithmetic(OperationKind.IsClose);
        var logit = new SpecialArithmetic(OperationKind.LogitGradient, epsilon: .125f);
        var law = new SampleTransform(SampleLaw.Bernoulli, SampleInputs.Like, ScalarType.Float32, .25f, 0);
        long[] wide = [.. Enumerable.Range(0, length).Select(i => (long)(i % 257) << 44)];
        int[] bits = [.. Enumerable.Range(0, length).Select(i => i * 631 & 0x00ffffff)];
        var integer = new SampleTransform(SampleLaw.Integer, SampleInputs.Fixed, ScalarType.Int64, -7, 9);
        var x = new float[length];
        var y = new byte[length];
        var indices = new long[length];
        Compare("isclose", length, approx, [F(length), F(length)], [left, right], new(ScalarType.Bool, [length]), () =>
        {
            for (int i = 0; i < length; ++i) y[i] = ManagedArithmetic.Close(p[i], q[i], approx) ? (byte)1 : (byte)0;
        }, () => y);
        Compare("logit backward", length, logit, [F(length), F(length)], [left, right], F(length), () =>
        {
            for (int i = 0; i < length; ++i)
                x[i] = q[i] < .125f || q[i] > .875f ? 0f : p[i] / (q[i] * (1f - q[i]));
        }, () => Bytes(x));
        Compare("Bernoulli 53-bit", length, law, [F(length), I(length)], [left, Bytes(wide)], F(length), () =>
        {
            for (int i = 0; i < length; ++i)
                x[i] = wide[i] * (1d / SampleTransform.WideResolution) < .25 ? 1f : 0f;
        }, () => Bytes(x));
        Compare("Integer 24-bit", length, integer, [new(ScalarType.Int32, [length])], [Bytes(bits)], I(length), () =>
        {
            for (int i = 0; i < length; ++i) indices[i] = (bits[i] & 15) - 7;
        }, () => Bytes(indices));

        const int rows = 32, columns = 511;
        var maximum = new float[columns];
        var sample = left.AsMemory(0, rows * columns * sizeof(float));
        Compare("Segment maximum", rows * columns, new SegmentReduction(SegmentMethod.Maximum),
            [F(rows, columns), I(1)], [sample, BitConverter.GetBytes((long)rows)], F(1, columns), () =>
        {
            Array.Fill(maximum, float.NegativeInfinity);
            for (int r = 0; r < rows; ++r)
            for (int c = 0; c < columns; ++c)
            {
                float value = p[r * columns + c];
                if (float.IsNaN(value) || value > maximum[c]) maximum[c] = value;
            }
        }, () => Bytes(maximum));

        void Compare(string name, int size, PortableOperation operation, TensorSpec[] shapes,
            ReadOnlyMemory<byte>[] data, TensorSpec output, Action scalar, Func<byte[]> expected)
        {
            var result = new byte[output.Bytes];
            double reference = Time(scalar, size);
            double kernel = Time(() => ManagedArithmetic.Run(operation, shapes, data, output, result, default), size);
            Assert.Equal(expected(), result);
            log.WriteLine($"{name}, {size} elements. Scalar {reference:F3} ns/element, kernel {kernel:F3} ns/element. " +
                $"Vector512={Vector512.IsHardwareAccelerated}, Vector256={Vector256.IsHardwareAccelerated}, " +
                $"Vector128={Vector128.IsHardwareAccelerated}.");
        }

        static double Time(Action run, int size)
        {
            for (int i = 0; i < 16; ++i) run();
            Span<double> elapsed = stackalloc double[7];
            for (int round = 0; round < elapsed.Length; ++round)
            {
                long t = Stopwatch.GetTimestamp();
                for (int i = 0; i < 32; ++i) run();
                elapsed[round] = Stopwatch.GetElapsedTime(t).TotalNanoseconds / (32 * size);
            }
            elapsed.Sort();
            return elapsed[3];
        }
    }
}
