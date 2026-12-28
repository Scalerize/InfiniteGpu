using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using Xunit;
using Xunit.Abstractions;

namespace InfiniteGPU.RuntimeTests;

public sealed class ManagedArithmeticTests(ITestOutputHelper log)
{
    private static TensorSpec F(params long[] shape) => new(ScalarType.Float32, shape);
    private static byte[] Bytes(params float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();

    [Fact]
    public void SmallSampleGradientsAgreeWithAnalyticQuantilesAndRejectUnqualifiedTails()
    {
        var beta = new SpecialArithmetic(OperationKind.DirichletGradient);
        var gamma = new SpecialArithmetic(OperationKind.GammaGradient);
        foreach (float a in new[] {.125f,.5f,1f,2f,3f})
        foreach (float x in new[] {1e-8f,.015625f,.125f,.25f})
        {
            double exact = -x * Math.Log(x) / (a * (1 - x)); // Beta(a,1)
            Assert.InRange(Math.Abs(ManagedArithmetic.Evaluate(beta,x,a,a+1)-exact),0,1e-6);
        }
        Assert.Equal(0f, ManagedArithmetic.Evaluate(gamma,1,0));
        Assert.Equal(.806979116825318f, ManagedArithmetic.Evaluate(gamma,1,.5f));
        Assert.Throws<InvalidDataException>(() => ManagedArithmetic.Evaluate(gamma,1,.76f));
        Assert.Throws<InvalidDataException>(() => ManagedArithmetic.Evaluate(beta,.2f,1,.75f));
    }

    [Fact]
    public void VectorAndRemainderLanesPreserveSignBitAndNaNPayloads()
    {
        float[] xs = [0, -0f, BitConverter.UInt32BitsToSingle(0x7fc0abcd), float.Epsilon,
            float.PositiveInfinity, float.NegativeInfinity, -4, 3];
        float[] ys = [-0f, 0, float.NaN, -2, -.125f];
        foreach (int length in new[] {1, 3, 7, 8, 15, 16, 17, 31, 32, 33, 65, 257})
        foreach (int width in new[] {1, length})
        {
            var a = Enumerable.Range(0, length).Select(i => xs[i % xs.Length]).ToArray();
            var b = Enumerable.Range(0, width).Select(i => ys[i % ys.Length]).ToArray();
            var result = new byte[length * sizeof(float)];
            var inputs = new[] {F(length), F(width)};
            var data = new ReadOnlyMemory<byte>[] { Bytes(a), Bytes(b) };
            ManagedArithmetic.Run(new SpecialArithmetic(OperationKind.CopySign), inputs, data, F(length), result, default);
            var expected = a.Select((v, i) => MathF.CopySign(v, b[i % width])).ToArray();
            Assert.Equal(Bytes(expected), result);
            var bits = new byte[length];
            ManagedArithmetic.Run(new SpecialArithmetic(OperationKind.SignBit), [F(length)], [result],
                new(ScalarType.Bool, [length]), bits, default);
            Assert.Equal(expected.Select(v => float.IsNegative(v) ? (byte)1 : (byte)0).ToArray(), bits);
        }
    }

    [Fact]
    public void SpecialFunctionsFollowThePinnedInfiniteLimits()
    {
        foreach (float x in new[] {float.PositiveInfinity, float.NegativeInfinity})
        {
            Assert.True(float.IsNaN(ManagedArithmetic.Evaluate(new(OperationKind.AiryAi), x)));
            Assert.Equal(0f, ManagedArithmetic.Evaluate(new(OperationKind.SphericalBesselJ0), x));
        }
    }

    [Fact]
    public void GammaAndBesselIdentitiesHoldAcrossPiecewiseBoundaries()
    {
        foreach (float x in new[] {.01f, .5f, .99f, 1, 2, 5, 6, 11.99f, 12, 12.01f, 100, 200})
        {
            float Value(OperationKind kind) => ManagedArithmetic.Evaluate(new(kind), x);
            double wronskian = Value(OperationKind.BesselJ1) * Value(OperationKind.BesselY0) -
                Value(OperationKind.BesselJ0) * Value(OperationKind.BesselY1);
            Assert.InRange(Math.Abs(wronskian * x - 2 / Math.PI), 0, 1e-6);
            float lower = ManagedArithmetic.Evaluate(new(OperationKind.GammaP), x, x + .2f);
            float upper = ManagedArithmetic.Evaluate(new(OperationKind.GammaQ), x, x + .2f);
            Assert.InRange(MathF.Abs(lower + upper - 1), 0, 1e-6f);
            var next = ManagedArithmetic.Evaluate(new(OperationKind.Digamma), x + 1);
            Assert.InRange(MathF.Abs(Value(OperationKind.Digamma) + 1 / x - next), 0, 1e-5f);
        }
    }

    [Fact]
    public void IntegerPairsAndFloatingPredicatesBroadcastWithoutTiling()
    {
        TensorSpec Long(params long[] shape) => new(ScalarType.Int64, shape);
        byte[] Ints(params long[] x) => MemoryMarshal.AsBytes(x.AsSpan()).ToArray();
        byte[] target = new byte[6 * sizeof(long)];
        ManagedArithmetic.Run(new SpecialArithmetic(OperationKind.Gcd), [Long(2, 1), Long(3)],
            [Ints(-12, long.MinValue), Ints(0, 2, -3)], Long(2, 3), target, default);
        Assert.Equal(Ints(12, 2, 3, long.MinValue, 2, 1), target);
        byte[] flags = new byte[6];
        ManagedArithmetic.Run(new SpecialArithmetic(OperationKind.IsClose, equalNaN: true), [F(2, 1), F(3)],
            [Bytes(1, float.NaN), Bytes(1.000001f, float.PositiveInfinity, float.NaN)],
            new(ScalarType.Bool, [2, 3]), flags, default);
        Assert.Equal(new byte[] {1, 0, 0, 0, 0, 1}, flags);
    }

    [Fact]
    public void RefuseAliasingInvalidLayoutsAndExcessiveIterations()
    {
        var op = new SpecialArithmetic(OperationKind.CopySign);
        var source = Bytes(1, 2);
        Assert.Throws<InvalidDataException>(() => ManagedArithmetic.Run(op, [F(2), F(1)], [source, Bytes(1)], F(2), source, default));
        Assert.Throws<InvalidDataException>(() => ManagedArithmetic.Run(op, [F(1), F(1)], [source, Bytes(1)], F(2), new byte[8], default));
        Assert.Throws<InvalidDataException>(() => ManagedArithmetic.Shape(op, [F(2), F(3)]));
        Assert.Throws<InvalidDataException>(() => new SpecialArithmetic(OperationKind.PolyGamma, order: 17));
        Assert.Throws<InvalidDataException>(() => new SpecialArithmetic(OperationKind.IsClose, absoluteTolerance: float.NaN));
        Assert.Throws<InvalidDataException>(() => ManagedArithmetic.Evaluate(new(OperationKind.MvLogGamma, 2), .5f));
        Assert.Throws<OperationCanceledException>(() => ManagedArithmetic.Run(op, [F(2), F(1)], [source, Bytes(1)], F(2),
            new byte[8], new CancellationToken(true)));
    }

    [Fact]
    public void ContiguousDifferencesMasksAndLeadingSumsPreserveScalarOrdering()
    {
        float[] pattern = [0f, -0f, float.Epsilon, -float.Epsilon, 3f, float.MaxValue,
            -float.MaxValue, float.PositiveInfinity, float.NegativeInfinity, float.NaN, -.125f];
        foreach (int width in new[] {1, 3, 8, 15, 16, 17, 31, 32, 33, 63, 64, 65, 16387})
        {
            const int rows = 4;
            int n = rows * width;
            var x = Enumerable.Range(0, n).Select(i => pattern[i % pattern.Length]).ToArray();
            var shape = F(rows, width);
            var raw = Bytes(x);
            foreach (bool asBytes in new[] {false, true})
            {
                var mask = Enumerable.Range(0, n).Select(i => (byte)(asBytes ? i % 256 : i % 2)).ToArray();
                var maskSpec = new TensorSpec(asBytes ? ScalarType.UInt8 : ScalarType.Bool, [rows, width]);
                var result = new byte[n * sizeof(float)];
                ManagedArithmetic.Run(new TensorSeries(OperationKind.MaskScale, scale: -.125f, variant: asBytes),
                    [shape, maskSpec], [raw, mask], shape, result, default);
                Compare(x.Select((value, i) => value * mask[i] * -.125f).ToArray(), result);
            }
            foreach (int axis in new[] {0, 1})
            {
                if (width == 1 && axis == 1) continue;
                var output = axis == 0 ? F(rows - 1, width) : F(rows, width - 1);
                var result = new byte[output.Bytes];
                ManagedArithmetic.Run(new TensorSeries(OperationKind.Difference, axis),
                    [shape], [raw], output, result, default);
                var expected = new float[output.Bytes / sizeof(float)];
                for (int i = 0; i < expected.Length; ++i)
                {
                    int source = axis == 0 ? i : i + i / (width - 1);
                    expected[i] = x[source + (axis == 0 ? width : 1)] - x[source];
                }
                Compare(expected, result);
            }
            var sums = new float[width];
            var summed = new byte[sizeof(float) * width];
            for (int i = 0; i < x.Length; ++i) sums[i % width] += x[i];
            ManagedArithmetic.Run(new TensorSeries(OperationKind.SumToSize, dimensions: [width]),
                [shape], [raw], F(width), summed, default);
            Compare(sums, summed);
        }

        static void Compare(float[] expected, byte[] result)
        {
            var observed = MemoryMarshal.Cast<byte, float>(result);
            Assert.Equal(expected.Length, observed.Length);
            for (int i = 0; i < expected.Length; ++i)
                if (!float.IsNaN(expected[i]) || !float.IsNaN(observed[i]))
                    Assert.Equal(BitConverter.SingleToUInt32Bits(expected[i]), BitConverter.SingleToUInt32Bits(observed[i]));
        }
    }

    [Fact]
    public void CompareCopySignThroughputWithScalarReference()
    {
        const int length = 16387;
        var a = Enumerable.Range(0, length).Select(i => (float)i).ToArray();
        var b = Enumerable.Range(0, length).Select(i => (float)(i % 5 - 2)).ToArray();
        var expected = new float[length];
        var target = new byte[length * sizeof(float)];
        var op = new SpecialArithmetic(OperationKind.CopySign);
        var inputs = new[] {F(length), F(length)};
        ReadOnlyMemory<byte>[] data = [Bytes(a), Bytes(b)];
        void Kernel() => ManagedArithmetic.Run(op, inputs, data, inputs[0], target, default);
        void Scalar()
        {
            for (int i = 0; i < length; ++i) expected[i] = MathF.CopySign(a[i], b[i]);
        }

        static double PerElement(Action action, int elements)
        {
            for (int i = 0; i < 16; ++i) action();
            const int repetitions = 32;
            Span<double> elapsed = stackalloc double[7];
            for (int round = 0; round < elapsed.Length; ++round)
            {
                var start = Stopwatch.GetTimestamp();
                for (int i = 0; i < repetitions; ++i) action();
                elapsed[round] = Stopwatch.GetElapsedTime(start).TotalNanoseconds / (repetitions * elements);
            }
            elapsed.Sort();
            return elapsed[elapsed.Length / 2];
        }

        void Compare(OperationKind kind, int elements, Action scalar, Action optimized, Func<byte[]> reference, byte[] result)
        {
            double baseline = PerElement(scalar, elements);
            double vectorized = PerElement(optimized, elements);
            Assert.Equal(reference(), result);
            log.WriteLine($"{kind} {elements} FP32, Vector512={Vector512.IsHardwareAccelerated}, native lanes={Vector<float>.Count}, " +
                $"scalar={baseline:F3} ns/element, kernel={vectorized:F3} ns/element.");
        }

        Compare(op.Kind, length, Scalar, Kernel, () => Bytes(expected), target);

        void Run(PortableOperation operation, TensorSpec[] shapes, ReadOnlyMemory<byte>[] values,
            TensorSpec output, Action scalar, Func<byte[]> reference)
        {
            var result = new byte[output.Bytes];
            Compare(operation.Kind, shapes[0].Bytes / 4, scalar, () => ManagedArithmetic.Run(operation, shapes, values, output,
                result, default), reference, result);
        }
        var bits = new byte[length];
        Run(new SpecialArithmetic(OperationKind.SignBit), [inputs[1]], [data[1]], new(ScalarType.Bool, [length]), () =>
        {
            for (int i = 0; i < length; ++i) bits[i] = float.IsNegative(b[i]) ? (byte)1 : (byte)0;
        }, () => bits);
        var mask = Enumerable.Range(0, length).Select(i => (byte)(i % 5)).ToArray();
        Run(new TensorSeries(OperationKind.MaskScale, scale: .125f, variant: true),
            [inputs[0], new(ScalarType.UInt8, [length])], [data[0], mask], inputs[0], () =>
        {
            for (int i = 0; i < length; ++i) expected[i] = a[i] * mask[i] * .125f;
        }, () => Bytes(expected));
        var difference = new float[length - 1];
        Run(new TensorSeries(OperationKind.Difference), [inputs[0]], [data[0]], F(length - 1), () =>
        {
            for (int i = 0; i < length - 1; ++i) difference[i] = a[i + 1] - a[i];
        }, () => Bytes(difference));
        const int rows = 16, columns = 1024;
        var sums = new float[columns];
        Run(new TensorSeries(OperationKind.SumToSize, dimensions: [columns]), [F(rows, columns)],
            [data[0][..(rows * columns * 4)]], F(columns), () =>
        {
            Array.Clear(sums);
            for (int row = 0; row < rows; ++row)
            for (int column = 0; column < columns; ++column) sums[column] += a[row * columns + column];
        }, () => Bytes(sums));
    }
}
