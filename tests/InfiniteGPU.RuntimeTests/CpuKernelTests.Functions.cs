using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Xunit;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed partial class CpuKernelTests
{
    private static readonly OperationKind[] MathKinds =
    [
        OperationKind.Acos, OperationKind.Acosh, OperationKind.Asin, OperationKind.Asinh,
        OperationKind.Atan, OperationKind.Atanh, OperationKind.Cos, OperationKind.Cosh,
        OperationKind.Exp, OperationKind.Log, OperationKind.Log2, OperationKind.Log10,
        OperationKind.Sin, OperationKind.Sinh, OperationKind.Tan, OperationKind.Tanh,
        OperationKind.Sigmoid, OperationKind.Rsqrt, OperationKind.Relu, OperationKind.Pow,
        OperationKind.Frac, OperationKind.Deg2Rad, OperationKind.Rad2Deg, OperationKind.Log1P, OperationKind.ExpM1,
        OperationKind.LogSigmoidBuffer, OperationKind.FMin, OperationKind.FMax, OperationKind.Hypot, OperationKind.AddRelu
    ];

    public static TheoryData<OperationKind> Functions => new(MathKinds);

    [Theory]
    [MemberData(nameof(Functions))]
    public void VectorFunctionsRespectBoundariesAndDomainErrors(OperationKind kind)
    {
        float[] edges = [0f, -0f, float.Epsilon, -float.Epsilon, 0.125f, -0.5f, 1, -1, 1.5f, -2.5f,
            float.NaN, float.PositiveInfinity, float.NegativeInfinity, 90, -90, 1e-6f, -1e-6f,
            MathF.BitDecrement(1), MathF.BitIncrement(1), float.MaxValue, float.MinValue];
        int size = 16397;
        var (program, inputs) = Case(kind, size);
        var cpu = OrtRegionBackend.Cpu(1);
        using var kernel = cpu.Bind(program).Compile(program, default);
        Assert.True(CpuVectors.Supports(program, 0));
        using var native = cpu.Compile(program, default);
        VerifyNear(kind, Assert.Single(native.Run(inputs, default)), Assert.Single(kernel.Run(inputs, default)));
        for (int port = 0; port < inputs.Length; ++port)
        {
            var values = MemoryMarshal.Cast<byte, float>(inputs[port].AsSpan());
            for (int i = 0; i < size; ++i) values[i] = edges[(i + 11 * port) % edges.Length];
        }
        var expected = new float[size];
        for (int i = 0; i < size; ++i)
            expected[i] = Scalar(kind, edges[i % edges.Length], edges[(i + 11) % edges.Length]);
        if (kind == OperationKind.AddRelu)
        {
            // The common add+relu contract excludes non-finite numbers and negative zero.
            Assert.Throws<NotSupportedException>(() => kernel.Run(inputs, default));
            Assert.Throws<NotSupportedException>(() => native.Run(inputs, default));
            return;
        }
        var actual = Assert.Single(kernel.Run(inputs, default));
        Assert.Equal("ManagedCpu", kernel.ObservedTarget?.Provider);
        VerifyNear(kind, MemoryMarshal.AsBytes(expected.AsSpan()), actual);
    }

    private static void VerifyNear(OperationKind kind, ReadOnlySpan<byte> expected, ReadOnlySpan<byte> actual)
    {
        Assert.Equal(expected.Length, actual.Length);
        var a = MemoryMarshal.Cast<byte, float>(expected);
        var b = MemoryMarshal.Cast<byte, float>(actual);
        bool exact = !MathKinds.Contains(kind);
        for (int i = 0; i < a.Length; ++i)
        {
            if (BitConverter.SingleToUInt32Bits(a[i]) == BitConverter.SingleToUInt32Bits(b[i]) ||
                float.IsNaN(a[i]) && float.IsNaN(b[i])) continue;
            if (!exact && float.IsFinite(a[i]) && float.IsFinite(b[i]) &&
                MathF.Abs(a[i] - b[i]) <= 3e-6f * MathF.Max(1f, MathF.Abs(a[i]))) continue;
            Assert.Fail($"{kind}[{i}] expected {a[i]:R}, received {b[i]:R}.");
        }
    }

    [Theory]
    [InlineData(OperationKind.Add)]
    [InlineData(OperationKind.Sub)]
    [InlineData(OperationKind.Mul)]
    [InlineData(OperationKind.Div)]
    [InlineData(OperationKind.Pow)]
    [InlineData(OperationKind.FMin)]
    [InlineData(OperationKind.FMax)]
    [InlineData(OperationKind.Hypot)]
    [InlineData(OperationKind.AddRelu)]
    public void BroadcastSupportsBothOperandOrdersWithoutExpandingScalars(OperationKind kind)
    {
        var scalar = new TensorSpec(ScalarType.Float32, []);
        var vector = new TensorSpec(ScalarType.Float32, [16391]);
        var values = Enumerable.Range(1, 16391).Select(i => (i % 71 + 1) / 23f).ToArray();
        byte[][] data = [BitConverter.GetBytes(0.5f), MemoryMarshal.AsBytes(values.AsSpan()).ToArray()];
        var cpu = OrtRegionBackend.Cpu(1);
        foreach (bool first in new[] { true, false })
        {
            var graph = new Region([scalar, vector], [new(new TensorOperation(kind),
                first ? [0, 1] : [1, 0])], [2], 1 << 20);
            var expected = values.Select(x => first ? Scalar(kind, 0.5f, x) : Scalar(kind, x, 0.5f)).ToArray();
            using var kernel = cpu.Bind(graph).Compile(graph, default);
            var actual = Assert.Single(kernel.Run(data, default));
            Assert.Equal("ManagedCpu", kernel.ObservedTarget?.Provider);
            VerifyNear(kind, MemoryMarshal.AsBytes(expected.AsSpan()), actual);
        }
    }

    [Fact]
    public void ReusedStoragePreservesFanOutCallerInputsAndPreviouslyReturnedOutputs()
    {
        var port = new TensorSpec(ScalarType.Float32, [2]);
        var graph = new Region([port],
            [new(new TensorOperation(OperationKind.Neg), [0]),
             new(new TensorOperation(OperationKind.Add), [1, 1]),
             new(new TensorOperation(OperationKind.Mul), [1, 2]),
             new(new TensorOperation(OperationKind.Sub), [3, 0]),
             new(new TensorOperation(OperationKind.Abs), [4])], [1, 4, 5], 1024);
        byte[] source = MemoryMarshal.AsBytes(new float[] { 0.25f, -3 }.AsSpan()).ToArray();
        using var kernel = OrtRegionBackend.Cpu(1).Bind(graph).Compile(graph, default);
        var first = kernel.Run([source], default);
        var second = kernel.Run([new byte[8]], default);
        Assert.Equal(new float[] { 0.25f, -3 }, MemoryMarshal.Cast<byte, float>(source.AsSpan()).ToArray());
        Assert.Equal(new float[] { -0.25f, 3 }, Read(0));
        Assert.Equal(new float[] { -0.125f, 21 }, Read(1));
        Assert.Equal(new float[] { 0.125f, 21 }, Read(2));
        Assert.All(second, x => Assert.Equal(0f, BitConverter.ToSingle(x)));
        float[] Read(int i) => MemoryMarshal.Cast<byte, float>(first[i].AsSpan()).ToArray();
    }

    [Fact]
    public void CompareImplementationsWhenRequested()
    {
        if (Environment.GetEnvironmentVariable("INFINITEGPU_CPU_MEASUREMENTS") is { Length: > 0 } destination)
            Measure(destination);
    }
}
