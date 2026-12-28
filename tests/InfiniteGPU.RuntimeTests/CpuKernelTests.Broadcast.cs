using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Xunit;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed partial class CpuKernelTests
{
    [Theory]
    [InlineData(OperationKind.Add)]
    [InlineData(OperationKind.Mul)]
    [InlineData(OperationKind.Sub)]
    [InlineData(OperationKind.Div)]
    [InlineData(OperationKind.Pow)]
    [InlineData(OperationKind.FMin)]
    [InlineData(OperationKind.FMax)]
    [InlineData(OperationKind.Hypot)]
    [InlineData(OperationKind.AddRelu)]
    public void RowsChannelsAndOuterProductsAgreeWithScalarAndNative(OperationKind kind)
    {
        (long[] A, long[] B)[] layouts =
        [
            ([1, 3], [3]),
            ([2, 33], [33]),
            ([3, 5, 1, 19], [1, 5, 1, 1]),
            ([4, 1, 5, 1], [1, 7, 1, 13]),
            ([3, 1, 129], [2, 1, 5, 129]),
            ([1, 1, 1, 1, 4], [3, 2, 1, 1, 4]),
            ([4, 1], [1, 3]),
            ([1, 16391], [2, 1])
        ];
        foreach (var (a, b) in layouts)
        foreach (bool reverse in new[] { false, true })
        {
            var (program, data) = BroadcastCase(kind, reverse ? b : a, reverse ? a : b);
            var original = data.Select(port => port.ToArray()).ToArray();
            var cpu = OrtRegionBackend.Cpu(1);
            using var native = cpu.Compile(program, default);
            using var kernel = cpu.Bind(program).Compile(program, default);
            var observed = Assert.Single(kernel.Run(data, default));
            Assert.Equal("ManagedCpu", kernel.ObservedTarget?.Provider);
            VerifyNear(kind, Assert.Single(native.Run(data, default)), observed);

            var output = program.Values[^1];
            var expected = new float[output.Bytes / sizeof(float)];
            for (int i = 0; i < expected.Length; ++i) expected[i] = Scalar(kind, At(0, i), At(1, i));
            VerifyNear(kind, MemoryMarshal.AsBytes(expected.AsSpan()), observed);
            Assert.Equal(original[0], data[0]);
            Assert.Equal(original[1], data[1]);

            float At(int port, int i)
            {
                var dimensions = program.Values[port].Dimensions;
                int index = 0, stride = 1;
                for (int j = 1; j <= dimensions.Length; ++j)
                {
                    int extent = (int)output.Dimensions[^j];
                    if (dimensions[^j] > 1) index += i % extent * stride;
                    stride *= (int)dimensions[^j];
                    i /= extent;
                }
                return BitConverter.ToSingle(original[port], sizeof(float) * index);
            }
        }
    }

    private static (Region Program, byte[][] Data) BroadcastCase(OperationKind kind, long[] left, long[] right)
    {
        var program = new Region([new(ScalarType.Float32, left), new(ScalarType.Float32, right)],
            [new(new TensorOperation(kind), [0, 1])], [2], 64 << 20);
        return (program, [Data(0), Data(1)]);

        byte[] Data(int port)
        {
            var data = new byte[program.Values[port].Bytes];
            var values = MemoryMarshal.Cast<byte, float>(data.AsSpan());
            for (int i = 0; i < values.Length; ++i) values[i] = .125f + (i * 13 + 19 * port) % 491 / 127f;
            return data;
        }
    }

    [Fact]
    public void PrecisionIsKeptAtTinyInputsAndOnExactTies()
    {
        float[] tiny = [-1e-10f, 1e-10f, -float.Epsilon, float.Epsilon, -1e-7f, 1e-7f, 1e-6f, -0f, 0f, 1e-4f, -0.125f,
            0.125f, -0.12501f, 0.12501f, 0.0649f, -0.011f, -0.999f];
        foreach (var kind in new[] { OperationKind.Log1P, OperationKind.ExpM1, OperationKind.Sinh, OperationKind.Tanh })
        {
            var input = Enumerable.Range(0, 263).Select(i => tiny[i % tiny.Length]).ToArray();
            var storage = MemoryMarshal.AsBytes(input.AsSpan());
            CpuVectors.Run(kind, storage, default, storage, default);
            for (int i = 0; i < input.Length; ++i)
            {
                float reference = Scalar(kind, tiny[i % tiny.Length], 0);
                if (reference == 0) Assert.Equal(BitConverter.SingleToUInt32Bits(reference), BitConverter.SingleToUInt32Bits(input[i]));
                Assert.True(Math.Abs(input[i] - reference) <= 2e-6f * Math.Abs(reference),
                    $"{kind} at {tiny[i % tiny.Length]} expected {reference} got {input[i]}");
            }
        }

        foreach (var kind in new[] { OperationKind.FMin, OperationKind.FMax })
        {
            float[] a = [0f, -0f, -0f, float.NaN, 1, float.NegativeInfinity, float.PositiveInfinity, float.MaxValue];
            float[] b = [-0f, 0f, -0f, 1, float.NaN, float.MinValue, 0, float.MaxValue];
            var values = Enumerable.Range(0, 263).Select(i => a[i % a.Length]).ToArray();
            var other = Enumerable.Range(0, 263).Select(i => b[i % b.Length]).ToArray();
            var storage = MemoryMarshal.AsBytes(values.AsSpan());
            CpuVectors.Run(kind, storage, MemoryMarshal.AsBytes(other.AsSpan()), storage, default);
            for (int i = 0; i < values.Length; ++i)
            {
                float reference = Scalar(kind, a[i % a.Length], b[i % b.Length]);
                if (float.IsNaN(reference)) Assert.True(float.IsNaN(values[i]));
                else Assert.Equal(BitConverter.SingleToUInt32Bits(reference), BitConverter.SingleToUInt32Bits(values[i]));
            }
        }
    }

    [Fact]
    public void MeasureBroadcastsWhenRequested()
    {
        if (Environment.GetEnvironmentVariable("INFINITEGPU_CPU_BROADCAST_MEASUREMENTS") is not { Length: > 0 } path)
            return;
        using var output = new StreamWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None));
        output.WriteLine("Operation,Rows,Columns,ByColumn,ManagedUs,NativeUs,ManagedBytes,NativeBytes");
        foreach (var op in new[] { OperationKind.Add, OperationKind.Mul, OperationKind.Sub, OperationKind.Div })
        foreach (var (rows, width) in new[] { (3, 2), (1024, 3), (64, 32), (64, 128), (8, 4096), (64, 4096) })
        foreach (bool column in new[] { false, true })
        {
            var (program, data) = BroadcastCase(op, [rows, width], column ? [rows, 1] : [width]);
            var cpu = OrtRegionBackend.Cpu(1);
            using var native = cpu.Compile(program, default);
            using var kernel = ManagedCpu.Resolve(cpu, program, allowVectors: true).Compile(program, default);
            VerifyNear(op, Assert.Single(native.Run(data, default)), Assert.Single(kernel.Run(data, default)));
            var samples = new[] { new double[17], new double[17] };
            long[] bytes = new long[2];
            int iterations = Math.Clamp(32768 / (rows * width), 1, 32);
            for (int round = -3; round < 17; round++)
            for (int j = 0; j < 2; j++)
            {
                int i = j ^ (round & 1);
                var worker = i == 0 ? kernel : native;
                long allocated = GC.GetAllocatedBytesForCurrentThread();
                long start = Stopwatch.GetTimestamp();
                for (int k = 0; k < iterations; ++k) _ = worker.Run(data, default);
                long elapsed = Stopwatch.GetTimestamp() - start;
                bytes[i] = (GC.GetAllocatedBytesForCurrentThread() - allocated) / iterations;
                if (round >= 0) samples[i][round] = elapsed * 1e6 / Stopwatch.Frequency / iterations;
            }
            foreach (var group in samples) Array.Sort(group);
            output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"{op},{rows},{width},{column},{samples[0][8]:F3},{samples[1][8]:F3},{bytes[0]},{bytes[1]}"));
        }
    }
}
