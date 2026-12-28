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

public sealed class GatedLinearUnitTests(ITestOutputHelper log)
{
    [Theory]
    [InlineData(OperationKind.Glu, 128)]
    [InlineData(OperationKind.GluGradient, 212)]
    [InlineData(OperationKind.GluTangent, 240)]
    public void ChargesEverySplitAndRestoresTheCorrectProjection(OperationKind kind, long bytes)
    {
        var full = new TensorSpec(ScalarType.Float32, [2, 4]);
        var half = new TensorSpec(ScalarType.Float32, [2, 2]);
        var op = new GatedLinearUnit(kind, -1);
        TensorSpec[] inputs = kind switch
        {
            OperationKind.Glu => [full], OperationKind.GluGradient => [half, full], _ => [half, full, full]
        };
        Region Build(long budget) => new(inputs, [new(op, [.. Enumerable.Range(0, inputs.Length)])],
            [inputs.Length], budget);
        var region = Build(bytes);
        var expectedShape = kind == OperationKind.GluGradient ? full : half;
        Assert.True(expectedShape.Matches(region.Values[^1]));
        Assert.Equal(bytes, region.TensorBytes);
        Assert.Throws<InvalidDataException>(() => Build(bytes - 1));
        var odd = inputs.ToArray();
        odd[op.SampleIndex] = new(ScalarType.Float32, [2, 3]);
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(op, odd));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(new GatedLinearUnit(kind, 2), inputs));
        if (kind != OperationKind.Glu)
        {
            var wrong = inputs.ToArray();
            wrong[0] = new(ScalarType.Float32, [1, 2]);
            Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(op, wrong));
        }
        if (kind == OperationKind.GluTangent)
            Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(op, [half, full, half]));
        var graph = RegionModel.Compile(region, default);
        PortableRoundTrip.Check(region, graph);
        Assert.Throws<InvalidDataException>(() => PortableRegionGraph.Read(graph, default));
        byte[] signal = Bytes([2, 4, 0, 0, 6, 8, 0, 0]), seed = Bytes([1, 2, 3, 4]);
        byte[][] data = kind switch
        {
            OperationKind.Glu => [signal], OperationKind.GluGradient => [seed, signal],
            _ => [seed, signal, Bytes([1, 2, 2, -2, 3, 4, .25f, -.25f])]
        };
        byte[] expected = kind switch
        {
            OperationKind.Glu => seed,
            OperationKind.GluGradient => Bytes([.5f, 1, .5f, 2, 1.5f, 2, 4.5f, 8]),
            _ => Bytes([1.5f, -1, 1.875f, 1.5f])
        };
        using var cpu = OrtRegionBackend.Cpu(1).Compile(region, default);
        Assert.Equal(expected, Assert.Single(cpu.Run(data, default)));
        StrictGpuOracle.VerifyIfRequested(log, region, data, [expected]);
    }

    [Fact]
    public void StrictDirectMLKeepsTheSignalAndGateSeparate()
    {
        if (!OperatingSystem.IsWindows() ||
            Environment.GetEnvironmentVariable("INFINITEGPU_TEST_DML_ADAPTER") is not { } adapter) return;
        var gpu = OrtRegionBackend.DirectML(int.Parse(adapter, System.Globalization.CultureInfo.InvariantCulture));
        var gate = new GatedLinearUnit(OperationKind.Glu, 1);
        var program = new Region([new(ScalarType.Float32, [2, 4])], [new(gate, [0])], [1], 512);
        var input = Bytes([2, 4, 0, 0, 6, 8, 0, 0]);
        try
        {
            using var session = gpu.Compile(program, default);
            var actual = MemoryMarshal.Cast<byte, float>(Assert.Single(session.Run([input], default))).ToArray();
            log.WriteLine("DirectML GLU output {0}.", string.Join(", ", actual));
            Assert.Equal(new float[] { 1, 2, 3, 4 }, actual);
        }
        catch (RegionUnavailableException)
        {
            log.WriteLine("Adapter declined GLU compilation with CPU fallback disabled.");
        }
    }

    [Fact]
    public void ForwardAndReverseDirectionalProductsAreAdjoints()
    {
        var full = new TensorSpec(ScalarType.Float32, [2, 4]);
        var half = new TensorSpec(ScalarType.Float32, [2, 2]);
        var x = Bytes([.25f, .875f, -1.5f, .5f, .75f, -.5f, .3f, 2]);
        var dx = Bytes([2, -3, .25f, 1.1f, 3.2f, .7f, -.6f, -2]);
        var g = Bytes([.25f, 1.5f, 2, -1]);
        var y = Project(OperationKind.Glu, [full], [x]);
        var tangent = Project(OperationKind.GluTangent, [half, full, full], [y, x, dx]);
        var gradient = Project(OperationKind.GluGradient, [half, full], [g, x]);
        Assert.InRange(Math.Abs(Dot(g, tangent) - Dot(gradient, dx)), 0, 1e-5);

        static byte[] Project(OperationKind kind, TensorSpec[] inputs, byte[][] data)
        {
            var op = new GatedLinearUnit(kind, -1);
            var region = new Region(inputs, [new(op, [.. Enumerable.Range(0, inputs.Length)])], [inputs.Length], 512);
            using var cpu = OrtRegionBackend.Cpu(1).Compile(region, default);
            return Assert.Single(cpu.Run(data, default));
        }

        static double Dot(byte[] a, byte[] b)
        {
            var x = MemoryMarshal.Cast<byte, float>(a);
            var y = MemoryMarshal.Cast<byte, float>(b);
            Assert.Equal(x.Length, y.Length);
            double result = 0;
            for (int i = 0; i < x.Length; ++i) result += (double)x[i] * y[i];
            return result;
        }
    }

    private static byte[] Bytes(float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
}
