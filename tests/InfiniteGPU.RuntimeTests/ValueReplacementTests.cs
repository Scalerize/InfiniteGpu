using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.Delegation;
using InfiniteGPU.Runtime.OnnxRuntime;
using Xunit;
using Xunit.Abstractions;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class ValueReplacementTests(ITestOutputHelper log)
{
    [Fact]
    public void ClampRequiresAllThreeOperandsAndChargesEverySelection()
    {
        var op = new TensorOperation(OperationKind.TensorClamp);
        TensorSpec[] shapes = [F(2, 1), F(3), F(2, 3)];
        const long required = 8 + 12 + 24 + 24 + 11 * 24 + 8 * 6 + 4;
        var region = Program(op, shapes, required);
        Assert.Equal(required, region.TensorBytes);
        Assert.Equal(120L, RegionWork.Estimate(region));
        Assert.Throws<InvalidDataException>(() => Program(op, shapes, required - 1));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(op, shapes[..2]));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(op, [F(2, 3), F(4), F(2, 3)]));
        Assert.Throws<InvalidDataException>(() => new ValueThreshold(float.NaN, 0));
        Assert.Throws<InvalidDataException>(() => new NonFiniteReplacement(positiveInfinity: float.PositiveInfinity));
    }

    [Fact]
    public void SignedZerosNaNsAndReversedBoundsUseTheSameComparisonOnSupportedDevices()
    {
        Check(new ValueThreshold(-1, -0f), [F(6)],
            [B(-2, -1, -0f, 0, float.NaN, float.PositiveInfinity)], [-0f, -0f, -0f, 0, float.NaN, float.PositiveInfinity]);
        Check(new NonFiniteReplacement(-0f, 3, -7), [F(6)],
            [B(float.NaN, float.NegativeInfinity, -0f, 0, float.PositiveInfinity, 8)], [-0f, -7, -0f, 0, 3, 8]);
        Check(new TensorOperation(OperationKind.TensorClamp), [F(2, 1), F(3), F(2, 3)],
            [B(-4, 3), B(-0f, 2, float.NaN), B(1, -2, 4, 8, float.NaN, .5f)],
            [-0f, -2, float.NaN, 3, float.NaN, float.NaN]);
        Check(new TensorOperation(OperationKind.AddRelu), [F(2, 1), F(3)], [B(-4, 3), B(2, 5, -12)], [0, 1, 0, 5, 8, 0]);
        Check(new TensorOperation(OperationKind.AddRelu), [F(2), F(2)],
            [B(float.MaxValue, float.MinValue), B(float.MaxValue, float.MinValue)], [float.MaxValue, 0]);
    }

    private void Check(PortableOperation op, TensorSpec[] shapes, byte[][] data, float[] expected)
    {
        var region = Program(op, shapes, 4096);
        var bytes = RegionModel.Compile(region, default);
        PortableRoundTrip.Check(region, bytes);
        Assert.Throws<InvalidDataException>(() => PortableRegionGraph.Read(bytes, default));
        using var cpu = OrtRegionBackend.Cpu(1).Compile(region, default);
        Verify(cpu);
        if (!OperatingSystem.IsWindows() ||
            Environment.GetEnvironmentVariable("INFINITEGPU_TEST_DML_ADAPTER") is not { } adapter) return;
        var gpu = OrtRegionBackend.DirectML(int.Parse(adapter, System.Globalization.CultureInfo.InvariantCulture));
        ICompiledRegion session;
        try { session = gpu.Compile(region, default); }
        catch (RegionUnavailableException)
        {
            log.WriteLine($"Strict DirectML declined {op.Kind} before execution.");
            return;
        }
        using (session)
        {
            Verify(session);
            log.WriteLine($"Verified {expected.Length} exact {op.Kind} values on strict DirectML.");
        }

        void Verify(ICompiledRegion kernel)
        {
            var actual = MemoryMarshal.Cast<byte, float>(Assert.Single(kernel.Run(data, default)));
            Assert.Equal(expected.Length, actual.Length);
            for (int i = 0; i < actual.Length; ++i)
                Assert.True(expected[i].Equals(actual[i]) &&
                    (actual[i] != 0 || float.IsNegative(expected[i]) == float.IsNegative(actual[i])),
                    $"{op.Kind} element {i}, expected {expected[i]:R}, got {actual[i]:R}.");
        }
    }

    private static Region Program(PortableOperation op, TensorSpec[] shapes, long budget) =>
        new(shapes, [new(op, [.. Enumerable.Range(0, shapes.Length)])], [shapes.Length], budget);
    private static TensorSpec F(params long[] shape) => new(ScalarType.Float32, shape);
    private static byte[] B(params float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
}
