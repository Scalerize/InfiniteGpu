using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.Delegation;
using InfiniteGPU.Runtime.OnnxRuntime;
using Onnx;
using Xunit;
using Xunit.Abstractions;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class DivisionTests(ITestOutputHelper log)
{
    [Theory]
    [InlineData(OperationKind.Remainder)]
    [InlineData(OperationKind.FloorDivide)]
    [InlineData(OperationKind.TruncateDivide)]
    public void BroadcastDivisionHandlesNegativeOperandsAndRoundingBoundaries(OperationKind kind)
    {
        float[] x = [1, -1, 7, -7, 29.5f, -29.5f];
        float[] y = [.1f, -.1f, 2, -2, .75f, -.75f];
        var inputs = new[] { new TensorSpec(ScalarType.Float32, [x.Length, 1]), new TensorSpec(ScalarType.Float32, [y.Length]) };
        Region Build(long available) => new(inputs, [new(new TensorOperation(kind), [0, 1])], [2], available);
        var program = Build(4096);
        Assert.Equal(new long[] { x.Length, y.Length }, program.Values[^1].Dimensions.ToArray());
        var bytes = RegionModel.Compile(program, default);
        var graph = ModelProto.Parser.ParseFrom(bytes).Graph;
        int size = x.Length * y.Length;
        long workspace = graph.Node.Sum(n => n.OpType is "Less" or "Greater" or "Equal" or "Or" or "Not" ? size : size * sizeof(float));
        long total = workspace + graph.Initializer.Count * sizeof(float) + inputs.Sum(s => s.Bytes);
        Assert.Equal(total, program.TensorBytes);
        Assert.Equal(graph.Node.Count * size, RegionWork.Estimate(program));
        Assert.Throws<InvalidDataException>(() => Build(total - 1));
        PortableRoundTrip.Check(program, bytes);
        Assert.Throws<InvalidDataException>(() => PortableRegionGraph.Read(bytes, default));
        Assert.Null(OperationNames.Onnx("", kind.ToString()));
        Verify(OrtRegionBackend.Cpu(1), default);
        if (OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("INFINITEGPU_TEST_DML_ADAPTER") is { } adapter)
            Verify(OrtRegionBackend.DirectML(int.Parse(adapter, System.Globalization.CultureInfo.InvariantCulture)),
                new(Processor.Gpu, true));

        void Verify(IRegionBackend backend, ExecutionPolicy policy)
        {
            var calibration = RegionCalibration.Measure([new(backend, 8 << 20)], policy, default, program);
            Assert.Equal(2, calibration.Measurements.Length);
            if (backend.Target.Processor == Processor.Gpu && calibration.Measurements.Any(p => !p.Supported))
            {
                log.WriteLine("{0} was excluded by strict GPU probes.", kind);
                return;
            }
            Assert.All(calibration.Measurements, sample => Assert.True(sample.Supported));
            var result = calibration.CreatePlanner().Execute(program, [Data(x), Data(y)], policy, default);
            Assert.Equal(backend.Target, result.Target);
            Assert.All(result.Placements, p => Assert.Equal(backend.Target, p.Target));
            var actual = MemoryMarshal.Cast<byte, float>(Assert.Single(result.Tensors));
            Assert.Equal(size, actual.Length);
            for (int i = 0; i < actual.Length; ++i)
            {
                float a = x[i / y.Length], b = y[i % y.Length];
                double floor = Math.Floor((double)a / b);
                float reference = kind switch
                {
                    OperationKind.FloorDivide => (float)floor,
                    OperationKind.TruncateDivide => MathF.Truncate(a / b),
                    _ => (float)(a - b * floor)
                };
                Assert.True(reference == actual[i],
                    $"{kind}({a}, {b}) expected {reference}, got {actual[i]} on {backend.Target}.");
            }
            log.WriteLine("{0} · {1} values verified on {2}.", kind, actual.Length, backend.Target);
        }
    }

    [Theory]
    [InlineData(OperationKind.Remainder)]
    [InlineData(OperationKind.FloorDivide)]
    [InlineData(OperationKind.TruncateDivide)]
    public void ZeroAndInfinityRetainTheirSigns(OperationKind kind)
    {
        float inf = float.PositiveInfinity, nan = float.NaN;
        float[] x = [0f, -0f, 0f, -0f, -2, 2, 1, -1, 1, -1, 0, inf, -inf, nan];
        float[] y = [2, 2, -2, -2, 2, -2, -inf, inf, 0f, -0f, 0, 2, 2, 1];
        float[] expected = kind switch
        {
            OperationKind.Remainder => [0f, -0f, 0f, -0f, -0f, 0f, -inf, inf, nan, nan, nan, nan, nan, nan],
            OperationKind.FloorDivide => [0f, -0f, -0f, 0f, -1, -1, -1, -1, inf, inf, nan, nan, nan, nan],
            _ => [0f, -0f, -0f, 0f, -1, -1, -0f, -0f, inf, inf, nan, inf, -inf, nan]
        };
        var spec = new TensorSpec(ScalarType.Float32, [x.Length]);
        var region = new Region([spec, spec], [new(new TensorOperation(kind), [0, 1])], [2], 2048);
        var result = new RegionRuntime([OrtRegionBackend.Cpu(1)]).Execute(region, [Data(x), Data(y)], default, default);
        var values = MemoryMarshal.Cast<byte, float>(Assert.Single(result.Tensors));
        Assert.Equal(expected.Length, values.Length);
        for (int i = 0; i < expected.Length; ++i)
            Assert.True(float.IsNaN(expected[i]) ? float.IsNaN(values[i]) :
                BitConverter.SingleToInt32Bits(expected[i]) == BitConverter.SingleToInt32Bits(values[i]),
                $"{kind}({x[i]}, {y[i]}) expected {expected[i]}, got {values[i]}.");
    }

    [Theory]
    [InlineData("floor", OperationKind.FloorDivide)]
    [InlineData("trunc", OperationKind.TruncateDivide)]
    public void DivisionModesAreValidatedAgainstTheSelectedOverload(string mode, OperationKind kind)
    {
        var x = new TensorSpec(ScalarType.Float32, [3]);
        var call = new AtenArguments(new AtenText("rounding_mode", mode));
        foreach (string name in new[] { "div", "divide" })
        {
            var rounded = AtenOperations.Resolve(name, "Tensor_mode")!;
            var unrounded = AtenOperations.Resolve(name, "Tensor")!;
            Assert.Equal(kind, AtenOperations.BindCall(rounded, [x, x], call).Operation.Kind);
            Assert.Throws<InvalidDataException>(() => AtenOperations.BindCall(unrounded, [x, x], call));
        }
    }

    private static byte[] Data(float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
}
