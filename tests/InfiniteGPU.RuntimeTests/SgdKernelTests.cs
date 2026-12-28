using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using InfiniteGPU.Runtime;
using Xunit;

namespace InfiniteGPU.RuntimeTests;

public sealed class SgdKernelTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(16)]
    [InlineData(65)]
    [InlineData(4095)]
    [InlineData(4096)]
    [InlineData(4097)]
    [InlineData(16384)]
    [InlineData(32777)]
    public void ScalarAndVectorUpdatesMatchBitForBit(int count)
    {
        var random = new Random(19041);
        var original = new float[count];
        var delta = new float[count];
        for (int i = 0; i < count; i++)
        {
            original[i] = random.NextSingle() * 4f - 2f;
            delta[i] = random.NextSingle() * 4f - 2f;
        }
        var actual = original.ToArray();
        var expected = original.ToArray();
        for (int step = 0; step < 3; step++)
        {
            Assert.True(SgdKernel.Apply(expected, delta, .031414f, default, vectorize: false));
            Assert.True(SgdKernel.Apply(actual, delta, .031414f, default, vectorize: true));
            Assert.True(MemoryMarshal.AsBytes(expected.AsSpan()).SequenceEqual(MemoryMarshal.AsBytes(actual.AsSpan())));
        }
    }

    [Theory]
    [InlineData(float.NaN)]
    [InlineData(float.NegativeInfinity)]
    [InlineData(float.PositiveInfinity)]
    [InlineData(float.MinValue)]
    public void RejectsNonFiniteUpdateInAnyPartOfTheBlock(float invalid)
    {
        foreach (bool simd in new[] { false, true })
        foreach (int i in new[] { 0, Vector<float>.Count - 1, 4095, 4096, 4102 })
        {
            float[] initial = new float[4103];
            initial[i] = float.MaxValue;
            float[] delta = new float[initial.Length];
            delta[i] = invalid;
            Assert.False(SgdKernel.Apply(initial, delta, 1, default, simd));
        }
    }

    [Fact]
    public void ValidateBeforeWriting()
    {
        float[] data = [1, 2, 3];
        Assert.Throws<InvalidDataException>(() => SgdKernel.TryApply(data, [1f], 1, default));
        Assert.Throws<InvalidDataException>(() => SgdKernel.TryApply(data.AsSpan(1), data.AsSpan(0, 2), 1, default));
        Assert.Throws<InvalidDataException>(() => SgdKernel.TryApply([], [], 1, default));
        foreach (float rate in new[] { -1f, 0f, float.NaN, float.PositiveInfinity })
            Assert.Throws<InvalidDataException>(() => SgdKernel.TryApply(data, [2f, 3f, 4f], rate, default));
        Assert.ThrowsAny<OperationCanceledException>(() => SgdKernel.TryApply(data, [1f, 2f, 3f], 1, new(true)));
        Assert.True(data.AsSpan().SequenceEqual([1f, 2f, 3f]));
    }

    [Fact]
    public void CheckLargeUpdateAndRecordWhenRequested()
    {
        string? directory = Environment.GetEnvironmentVariable("INFINITEGPU_SGD_METRICS");
        int passes = directory == null ? 1 : 101;
        var rows = new List<object>();
        foreach (int count in new[] { 8, 32, 64, 256, 4096, 16384, 1 << 20 })
        {
            var initial = new float[count];
            var delta = new float[count];
            for (int i = 0; i < count; i++)
            {
                initial[i] = (i % 43 - 21) / 8f;
                delta[i] = (i % 13 - 6) / 16f;
            }
            int repeat = directory == null ? 1 : Math.Max(1, 65536 / count);
            var expected = initial.ToArray();
            var actual = initial.ToArray();
            var scalar = new double[passes];
            var vector = new double[passes];
            long scalarBytes = 0, vectorBytes = 0;
            for (int sample = directory == null ? 0 : -8; sample < passes; sample++)
            {
                for (int run = 0; run < 2; run++)
                {
                    bool simd = ((sample + run) & 1) != 0;
                    var weights = simd ? actual : expected;
                    initial.CopyTo(weights, 0);
                    long bytes = GC.GetAllocatedBytesForCurrentThread();
                    long start = Stopwatch.GetTimestamp();
                    for (int i = 0; i < repeat; i++)
                        if (!SgdKernel.Apply(weights, delta, 1f / 32, default, simd))
                            throw new InvalidDataException("Invalid update.");
                    long elapsed = Stopwatch.GetTimestamp() - start;
                    long allocated = GC.GetAllocatedBytesForCurrentThread() - bytes;
                    if (sample < 0) continue;
                    if (simd) vectorBytes += allocated;
                    else scalarBytes += allocated;
                    (simd ? vector : scalar)[sample] = elapsed * 1e6 / Stopwatch.Frequency / repeat;
                }
                Assert.True(MemoryMarshal.AsBytes(expected.AsSpan()).SequenceEqual(MemoryMarshal.AsBytes(actual.AsSpan())));
            }
            if (directory == null) continue;
            Array.Sort(scalar);
            Array.Sort(vector);
            rows.Add(new
            {
                count, repeat, initial = Hash(initial), gradient = Hash(delta), result = Hash(actual),
                scalarMicroseconds = new { p50 = scalar[50], p95 = scalar[95], p99 = scalar[99] },
                vectorMicroseconds = new { p50 = vector[50], p95 = vector[95], p99 = vector[99] },
                scalarAllocatedBytes = scalarBytes, vectorAllocatedBytes = vectorBytes,
                medianGainPercent = 100 * (1 - vector[50] / scalar[50])
            });
        }
        if (directory == null) return;
        Directory.CreateDirectory(directory);
        var report = new { schema = 1, architecture = RuntimeInformation.ProcessArchitecture.ToString(),
            runtime = RuntimeInformation.FrameworkDescription, simd = Vector.IsHardwareAccelerated,
            lanes = Vector<float>.Count, passes, rate = 1f / 32, rows };
        File.WriteAllText(Path.Combine(directory, "sgd.json"),
            JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static string Hash(float[] data) =>
        Convert.ToHexStringLower(SHA256.HashData(MemoryMarshal.AsBytes(data.AsSpan())));
}
