using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Xunit;

namespace InfiniteGPU.RuntimeTests;

public sealed partial class CpuKernelTests
{
    [Theory]
    [InlineData(OperationKind.Identity)]
    [InlineData(OperationKind.Add)]
    [InlineData(OperationKind.Sub)]
    [InlineData(OperationKind.Mul)]
    public void SignedVectorsPreserveEveryBitIncludingOverflowAndUnalignedTails(OperationKind kind)
    {
        foreach (int count in new[] { 1, 7, 8, 16, 17, 4097, 8193, 16385 })
        {
            IntegerCase<int>(kind, count);
            IntegerCase<long>(kind, count);
        }
    }

    [Fact]
    public void MeasureSignedVectorPathsWhenRequested()
    {
        if (Environment.GetEnvironmentVariable("INFINITEGPU_CPU_INTEGER_MEASUREMENTS") is not { Length: > 0 } path) return;
        using var output = new StreamWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None));
        output.WriteLine("Operation,Elements,Runtime,Architecture,Vector128,Vector256,Vector512,Avx512F,AdvSimd," +
            "ColdOrtUs,ColdManagedUs,WarmOrtUs,WarmManagedUs,ScalarUs,PrimitivesUs,ManagedBytes,PrimitiveBytes,OrtBytes");
        foreach (var kind in new[] { OperationKind.Identity, OperationKind.Add, OperationKind.Sub, OperationKind.Mul })
        foreach (int count in new[] { 31, 1024, 16387, 65537, 524289 })
        {
            IntegerCase<int>(kind, count, output);
            IntegerCase<long>(kind, count, output);
        }
    }

    private static void IntegerCase<T>(OperationKind kind, int count, TextWriter? output = null)
        where T : unmanaged, IBinaryInteger<T>, IMinMaxValue<T>
    {
        var type = typeof(T) == typeof(int) ? ScalarType.Int32 : ScalarType.Int64;
        var shape = new TensorSpec(type, [count]);
        bool unary = kind == OperationKind.Identity;
        var graph = new Runtime.TensorRegion(unary ? [shape] : [shape, shape],
            [new(new TensorOperation(kind), unary ? [0] : [0, 1])], [unary ? 1 : 2], 32L << 20);
        var cpu = OrtRegionBackend.Cpu(1);
        var backend = ManagedCpu.Resolve(cpu, graph, allowVectors: true);
        Assert.Equal("ManagedCpu", backend.Target.Provider);
        var data = new byte[unary ? 1 : 2][];
        int bytes = checked(count * Unsafe.SizeOf<T>());
        T[] palette = [T.MinValue, T.MaxValue, -T.One, T.Zero, T.One, T.CreateChecked(3), T.CreateChecked(-7)];
        for (int input = 0; input < data.Length; ++input)
        {
            data[input] = new byte[bytes];
            var elements = MemoryMarshal.Cast<byte, T>(data[input].AsSpan());
            for (int i = 0; i < count; ++i) elements[i] = palette[(input * 2 + i * (input + 1)) % palette.Length];
        }
        var expected = new byte[bytes];
        void Baseline()
        {
            var a = MemoryMarshal.Cast<byte, T>(data[0].AsSpan());
            var b = MemoryMarshal.Cast<byte, T>(data[^1].AsSpan());
            var result = MemoryMarshal.Cast<byte, T>(expected.AsSpan());
            for (int i = 0; i < result.Length; ++i)
                result[i] = kind switch
                {
                    OperationKind.Identity => a[i],
                    OperationKind.Add => unchecked(a[i] + b[i]),
                    OperationKind.Sub => unchecked(a[i] - b[i]),
                    OperationKind.Mul => unchecked(a[i] * b[i]),
                    _ => throw new InvalidOperationException()
                };
        }

        Baseline();
        var buffer = new byte[bytes + 2];
        buffer[0] = 0x5d;
        buffer[^1] = 0x7e;
        void ExecuteKernel() => CpuIntegerVectors.Run<T>(kind, data[0], unary ? default : data[1],
            buffer.AsSpan(1, bytes), default);
        ExecuteKernel();
        Assert.True(buffer.AsSpan(1, bytes).SequenceEqual(expected));
        Assert.Equal(0x5d, buffer[0]);
        Assert.Equal(0x7e, buffer[^1]);
        using var vector = backend.Compile(graph, default);
        using var native = cpu.Compile(graph, default);
        Assert.True(Assert.Single(vector.Run(data, default)).AsSpan().SequenceEqual(expected));
        Assert.True(Assert.Single(native.Run(data, default)).AsSpan().SequenceEqual(expected));
        if (output == null) return;

        void Cold(IRegionBackend source)
        {
            using var fresh = source.Compile(graph, default);
            _ = fresh.Run(data, default);
        }
        ReportCpuTimes($"{type}.{kind}", count, output, [() => Cold(cpu), () => Cold(backend),
            () => native.Run(data, default), () => vector.Run(data, default), Baseline, ExecuteKernel]);
    }
}
