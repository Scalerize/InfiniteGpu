using System.Numerics;
using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.Delegation;
using InfiniteGPU.Runtime.OnnxRuntime;
using Xunit;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class ManagedMatrixTests
{
    private static byte[] Bytes(params float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();

    [Theory]
    [InlineData(2)]
    [InlineData(9)]
    public void ExponentialAdjointMatchesANonsymmetricDirectionalDerivative(int order)
    {
        int count = order * order;
        var type = new TensorSpec(ScalarType.Float32, [2, order, order]);
        var adjoint = new MatrixRoutine(MatrixFunction.MatrixExpGradient);
        var shape = new MatrixLayout(adjoint, [type, type]);
        Assert.Equal((8L * count + order) * sizeof(double) + order * sizeof(int), shape.Workspace);
        long minimum = shape.Workspace + 3L * type.Bytes;
        Assert.Throws<InvalidDataException>(() => new Region([type, type], [new(adjoint, [0, 1])], [2], minimum - 1));
        var reverse = new Region([type, type], [new(adjoint, [0, 1])], [2], minimum);
        var wire = PortableRegionGraph.Compile(reverse);
        var direct = new Region([type], [new(new MatrixRoutine(MatrixFunction.MatrixExp), [0])], [1], minimum);
        float[] a = [.. Enumerable.Range(1, count * 2).Select(i => (i % 7 - 3) * .17f)];
        float[] g = [.. Enumerable.Range(1, count * 2).Select(i => (i % 5 - 2) * .19f)];
        var response = RegionRuntime.ManagedOnly.Execute(PortableRegionGraph.Read(wire),
            [Bytes(a), Bytes(g)], default, default).Tensors[0];
        var gradient = MemoryMarshal.Cast<byte, float>(response);
        const float h = 1f / 256;
        foreach (int i in new[] { 1, order, count + order - 1, count + order })
        {
            double numeric = (Probe(i, h) - Probe(i, -h)) / (2 * h);
            Assert.InRange(Math.Abs(gradient[i] - numeric), 0, 2e-4);
        }

        double Probe(int i, float offset)
        {
            float[] x = [.. a];
            x[i] += offset;
            var output = RegionRuntime.ManagedOnly.Execute(direct, [Bytes(x)], default, default).Tensors[0];
            var y = MemoryMarshal.Cast<byte, float>(output);
            double total = 0;
            for (int j = 0; j < y.Length; ++j) total += (double)y[j] * g[j];
            return total;
        }
    }

    [Fact]
    public void LogDeterminantRespectsSignSingularityAndFloatRange()
    {
        TensorSpec blocks = new(ScalarType.Float32, [5, 2, 2]);
        var program = new Region([blocks],
            [new(new MatrixRoutine(MatrixFunction.RealLogDeterminant) { CheckErrors = false }, [0]),
             new(new MatrixRoutine(MatrixFunction.LogDeterminant) { CheckErrors = false }, [0]),
             new(new MatrixRoutine(MatrixFunction.LogDeterminant, 1) { CheckErrors = false }, [0])], [1, 2, 3], 1 << 20);
        var result = RegionRuntime.ManagedOnly.Execute(program, [Bytes(
            0, 3, 2, 0, 0, -3, 2, 0, 0, 0, 0, 1,
            1e30f, 0, 0, 1e30f, 1e-30f, 0, 0, 1e-30f)], default, default).Tensors;
        var real = MemoryMarshal.Cast<byte, float>(result[0]);
        Assert.True(float.IsNaN(real[0]));
        Assert.Equal(MathF.Log(6), real[1]);
        Assert.Equal(float.NegativeInfinity, real[2]);
        Assert.InRange(Math.Abs(real[3] - 60 * Math.Log(10)), 0, 1e-5);
        Assert.InRange(Math.Abs(real[4] + 60 * Math.Log(10)), 0, 1e-5);
        Assert.Equal(new float[] { -1, 1, 0, 1, 1 }, MemoryMarshal.Cast<byte, float>(result[1]).ToArray());
        var magnitude = MemoryMarshal.Cast<byte, float>(result[2]);
        Assert.Equal(MathF.Log(6), magnitude[0]);
        Assert.Equal(real[1..].ToArray(), magnitude[1..].ToArray());
    }

    [Theory]
    [InlineData(3)]
    [InlineData(7)]
    [InlineData(16)]
    [InlineData(257)]
    public void InterleavedSpectrumMatchesAnIndependentDirectSumAndRoundTrips(int n)
    {
        var signal = Enumerable.Range(0, n).Select(i => (float)(i % 7 - 3) / 5).ToArray();
        var input = new TensorSpec(ScalarType.Float32, [n]);
        var forward = new FourierTransform(Spectrum.Half, FourierScale.None, false, [0], [n]);
        var inverse = new FourierTransform(Spectrum.Real, FourierScale.ByLength, true, [0], [n]);
        var region = new Region([input], [new(forward, [0]), new(inverse, [1])], [1, 2], 1 << 20);
        var cpu = new RegionRuntime([OrtRegionBackend.Cpu(1)]);
        var result = cpu.Execute(region, [Bytes(signal)], default, default);
        var pairs = MemoryMarshal.Cast<byte, float>(result.Tensors[0]);
        Assert.Equal(2 * (n / 2 + 1), pairs.Length);
        for (int i = 0; i <= n / 2; ++i)
        {
            Complex expected = Complex.Zero;
            for (int j = 0; j < n; ++j)
                expected += signal[j] * Complex.FromPolarCoordinates(1, -Math.Tau * i * j / n);
            Assert.InRange((new Complex(pairs[2 * i], pairs[2 * i + 1]) - expected).Magnitude, 0, 1e-5);
        }
        var actual = MemoryMarshal.Cast<byte, float>(result.Tensors[1]);
        for (int i = 0; i < n; ++i) Assert.InRange(Math.Abs(actual[i] - signal[i]), 0, 1e-5f);
    }

    [Fact]
    public void ComplexBoundariesPreservePhysicalBytesWithoutChangingTheLogicalShape()
    {
        var logical = new TensorSpec(ScalarType.Complex64, [3, 5]);
        var physical = logical.PhysicalPort();
        Assert.Equal(ScalarType.Float32, physical.Type);
        Assert.Equal([3L, 5L, 2L], physical.Dimensions.ToArray());
        Assert.Equal([3L, 5L], logical.Dimensions.ToArray());
        Assert.Equal(120, physical.Bytes);
        Assert.Equal(physical.Bytes, FxTensor.ByteCount(FxElementType.Complex64, [3, 5]));
        Assert.Equal(RegionPackage.Header(physical), RegionPackage.Header(logical));
        Assert.False(RegionPackage.Header(logical).SequenceEqual(RegionPackage.Header(new(ScalarType.Float32, [3, 10]))));
        Assert.Throws<InvalidDataException>(() => RegionPackage.Header(new(ScalarType.Complex64, new long[16].Select(_ => 1L).ToArray())));
        Assert.Throws<InvalidDataException>(() => FxTensor.ByteCount(FxElementType.Complex64, [(FxTensor.MaximumBytes / 8) + 1]));
        Assert.Throws<InvalidDataException>(() => new FxTensor(FxElementType.Complex64, [3, 5, 2], new byte[120]).Validate());
        Assert.Throws<NotSupportedException>(() => RegionShapes.Infer(new TensorOperation(OperationKind.Sin), [logical]));
    }

    [Fact]
    public void WorkspaceCountsBeforeAllocationIncludingPrimeLengthConvolution()
    {
        var fft = new FourierTransform(Spectrum.Full, FourierScale.None, false, [0], [17]);
        var input = new TensorSpec(ScalarType.Float32, [17]);
        long bytes = input.Bytes + 17 * sizeof(float) * 2 + (17 + 17 + 2 * 64) * sizeof(double) * 2;
        _ = new Region([input], [new(fft, [0])], [1], bytes);
        Assert.Throws<InvalidDataException>(() => new Region([input], [new(fft, [0])], [1], bytes - 1));
        Assert.Throws<InvalidDataException>(() => new FourierTransform(Spectrum.Full, FourierScale.None, false, [0, 0], [3, 3]));
        var huge = new FourierTransform(Spectrum.Full, FourierScale.None, false, [0], [int.MaxValue]);
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(huge, [input]));
        var inverse = new MatrixRoutine(MatrixFunction.Inverse);
        var matrix = new TensorSpec(ScalarType.Float32, [4, 4]);
        long inverseBytes = 2L * matrix.Bytes + new MatrixLayout(inverse, [matrix]).Workspace;
        _ = new Region([matrix], [new(inverse, [0])], [1], inverseBytes);
        Assert.Throws<InvalidDataException>(() => new Region([matrix], [new(inverse, [0])], [1], inverseBytes - 1));
    }

    [Fact]
    public void InvalidPivotIndefiniteAndSingularInputsDoNotEscapeCheckedKernels()
    {
        var matrix = new TensorSpec(ScalarType.Float32, [2, 2]);
        var pivots = new TensorSpec(ScalarType.Int32, [2]);
        var values = Bytes(1, 2, 2, 4);
        var output = new byte[16];
        var singular = new MatrixRoutine(MatrixFunction.Inverse);
        Assert.Throws<InvalidDataException>(() =>
            ManagedLinearAlgebra.Run(singular, [matrix], [values], matrix, output, default));
        Assert.Throws<InvalidDataException>(() =>
            ManagedLinearAlgebra.Run(new MatrixRoutine(MatrixFunction.Cholesky), [matrix], [values], matrix, output, default));
        var info = new byte[sizeof(int)];
        ManagedLinearAlgebra.Run(new MatrixRoutine(MatrixFunction.Inverse, 1) { CheckErrors = false },
            [matrix], [values], new(ScalarType.Int32, []), info, default);
        Assert.Equal(2, BitConverter.ToInt32(info));
        int[] malformed = [-2, 2];
        var invalid = MemoryMarshal.AsBytes(malformed.AsSpan()).ToArray();
        Assert.Throws<InvalidDataException>(() => ManagedLinearAlgebra.Run(new MatrixRoutine(MatrixFunction.LdlSolve),
            [matrix, pivots, matrix], [values, invalid, values], matrix, output, default));
        Assert.Throws<InvalidDataException>(() => ManagedLinearAlgebra.Run(new MatrixRoutine(MatrixFunction.LuSolve),
            [matrix, pivots, matrix], [values, invalid, values], matrix, output, default));
        Assert.Throws<OperationCanceledException>(() =>
            ManagedLinearAlgebra.Run(singular, [matrix], [values], matrix, output, new(true)));
        Assert.Throws<InvalidDataException>(() =>
            ManagedLinearAlgebra.Run(singular, [matrix], [values], matrix, values, default));
    }

    [Fact]
    public void PivotingUsesVectorRowsWithScalarTailsAndDoesNotMutateTheInput()
    {
        int n = 2 * Vector<double>.Count + 3;
        var a = new float[n * n];
        var expected = new float[n * n];
        var rhs = new float[n * n];
        for (int i = 0; i < n; ++i)
            for (int j = 0; j < n; ++j)
            {
                a[((i + 1) % n) * n + j] = i == j ? 3 : (i - j) * .001f;
                expected[i * n + j] = i - .25f * j;
            }
        for (int i = 0; i < n; ++i)
            for (int j = 0; j < n; ++j)
                for (int k = 0; k < n; ++k)
                    rhs[i * n + j] += a[i * n + k] * expected[k * n + j];
        var matrix = new TensorSpec(ScalarType.Float32, [n, n]);
        var data = Bytes(a);
        var answer = new byte[matrix.Bytes];
        ManagedLinearAlgebra.Run(new MatrixRoutine(MatrixFunction.Solve), [matrix, matrix],
            [data, Bytes(rhs)], matrix, answer, default);
        Assert.Equal(Bytes(a), data);
        var actual = MemoryMarshal.Cast<byte, float>(answer);
        for (int i = 0; i < actual.Length; ++i) Assert.InRange(Math.Abs(actual[i] - expected[i]), 0, 1e-5f);
    }
}
