using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using Xunit;

namespace InfiniteGPU.RuntimeTests;

public sealed class ManagedLaneTests
{
    [Fact]
    public void SignedProductsWidenBeforeAccumulatingAcrossTheTail()
    {
        foreach (int width in new[] { 7, 16, 31, 32, 63, 64, 257 }) SignedProduct(width);
    }

    private static void SignedProduct(int width)
    {
        const int rows = 8, inner = 263;
        var left = new byte[rows * inner];
        var right = new byte[inner * width];
        for (int i = 0; i < left.Length; ++i) left[i] = unchecked((byte)(i * 193 + 128));
        for (int i = 0; i < right.Length; ++i) right[i] = unchecked((byte)(i * 53 + i / width + 127));
        var reference = new int[rows * width];
        for (int i = 0; i < rows; ++i)
            for (int col = 0; col < width; ++col)
                for (int j = 0; j < inner; ++j)
                    reference[i * width + col] += unchecked((sbyte)left[i * inner + j] * (sbyte)right[j * width + col]);
        var operation = new MatrixRoutine(MatrixFunction.IntegerProduct);
        TensorSpec[] inputs = [new(ScalarType.Int8, [rows, inner]), new(ScalarType.Int8, [inner, width])];
        Check($"int-mm-{width}", operation, inputs, [left, right], MemoryMarshal.AsBytes(reference.AsSpan()).ToArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void QuantizationAndGradientRespectHalfTiesAndKeepChannelOrder(bool backward)
    {
        foreach (int width in new[] { 7, 8, 15, 16, 31, 32, 64, 4099 }) Quantization(backward, width);
    }

    private static void Quantization(bool backward, int width)
    {
        const int rows = 3, channels = 7;
        var x = new float[rows * channels * width];
        var dy = new float[x.Length];
        var scales = new float[channels];
        var zeros = new int[channels];
        var expected = new float[x.Length];
        for (int c = 0; c < channels; ++c)
        {
            scales[c] = (c % 2 + 1) * .125f;
            zeros[c] = c * 2 + 1;
        }
        for (int i = 0; i < x.Length; ++i)
        {
            int c = i / width % channels;
            float a = scales[c];
            x[i] = ((i % 521) - 260) * (.5f * a);
            dy[i] = (i % 101 - 50) * .125f;
            float q = backward ? MathF.Round(zeros[c] + x[i] / a) : MathF.Round(x[i] / a) + zeros[c];
            expected[i] = backward ? q is < -128 or > 127 ? 0 : dy[i] :
                (Math.Clamp(q, -128, 127) - zeros[c]) * a;
        }
        var operation = new AffineSimulation(1, -128, 127, 0, backward, backward, false, 1, null, 0);
        TensorSpec input = new(ScalarType.Float32, [rows, channels, width]);
        TensorSpec parameter = new(ScalarType.Float32, [channels]);
        TensorSpec[] inputs = backward ? [input, input, parameter, parameter] :
            [input, parameter, new(ScalarType.Int32, [channels])];
        var source = Bytes(x);
        ReadOnlyMemory<byte>[] data = backward ? [Bytes(dy), source, Bytes(scales), Bytes(Array.ConvertAll(zeros, v => (float)v))] :
            [source, Bytes(scales), MemoryMarshal.AsBytes(zeros.AsSpan()).ToArray()];
        Check(backward ? $"grad-{width}" : $"fake-quant-{width}", operation, inputs, data, Bytes(expected));
        var result = new byte[input.Bytes];
        foreach (int i in new[] { Vector<float>.Count - 1, x.Length - 1 })
        {
            var entries = MemoryMarshal.Cast<byte, float>(source);
            float original = entries[i];
            entries[i] = float.NaN;
            Assert.Throws<InvalidDataException>(() =>
                ManagedLinearAlgebra.Run(operation, inputs, data, input, result, default));
            entries[i] = original;
        }
    }

    private static byte[] Bytes(float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();

    // Opt in from a fresh process for each ISA setting. The same binary, inputs,
    // counter scope and numerical check run even when SIMD is disabled.
    internal static void Check(string name, PortableOperation operation, TensorSpec[] inputs,
        ReadOnlyMemory<byte>[] data, byte[] expected)
    {
        var output = RegionShapes.Infer(operation, inputs);
        var actual = new byte[output.Bytes];
        void Invoke() => ManagedLinearAlgebra.Run(operation, inputs, data, output, actual, default);
        Invoke();
        Assert.True(actual.AsSpan().SequenceEqual(expected), "The scalar oracle and production result differ.");
        string? path = Environment.GetEnvironmentVariable("INFINITEGPU_MANAGED_LANES");
        if (string.IsNullOrEmpty(path)) return;
        const int samples = 101;
        var elapsed = new long[samples];
        var allocated = new long[samples];
        for (int i = 0; i < 12; ++i) Invoke();
        for (int i = 0; i < samples; ++i)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            long start = Stopwatch.GetTimestamp();
            Invoke();
            elapsed[i] = Stopwatch.GetTimestamp() - start;
            allocated[i] = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.True(actual.AsSpan().SequenceEqual(expected));
        }
        using var file = new FileStream(Path.Combine(path, name + ".tsv"), FileMode.CreateNew);
        using var writer = new StreamWriter(file);
        writer.WriteLine("iteration\tticks\tfrequency\tallocated\tvectorBytes\tvector512\tinputBytes\toutputBytes");
        int width = Vector.IsHardwareAccelerated ? Vector<byte>.Count : 0;
        int bytes = inputs.Sum(i => i.Bytes);
        for (int i = 0; i < samples; ++i)
            writer.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"{i}\t{elapsed[i]}\t{Stopwatch.Frequency}\t{allocated[i]}\t{width}\t{Vector512.IsHardwareAccelerated}\t{bytes}\t{output.Bytes}"));
    }
}
