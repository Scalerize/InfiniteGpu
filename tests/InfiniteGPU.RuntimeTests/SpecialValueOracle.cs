using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.Delegation;
using InfiniteGPU.Runtime.OnnxRuntime;
using Onnx;
using Xunit;
using Xunit.Abstractions;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

internal static class SpecialValueOracle
{
    internal static void Verify(ITestOutputHelper log, OperationKind kind, float[] x,
        Func<OperationKind, double, double> reference)
    {
        var type = new TensorSpec(ScalarType.Float32, [x.Length]);
        var op = new TensorOperation(kind);
        Region Build(long budget) => new([type], [new(op, [0])], [1], budget);
        var region = Build(1 << 20);
        var bytes = RegionModel.Compile(region, default);
        var graph = ModelProto.Parser.ParseFrom(bytes).Graph;
        long stored = graph.Node.Sum(n => n.OpType is "Less" or "Equal" or "LessOrEqual" ? x.Length : type.Bytes) +
            graph.Initializer.Count * sizeof(float) + type.Bytes;
        Assert.Equal(stored, region.TensorBytes);
        Assert.Equal(graph.Node.Count * x.Length, RegionWork.Estimate(region));
        Assert.Throws<InvalidDataException>(() => Build(stored - 1));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(op, [new(ScalarType.Int64, [2])]));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(op, [type, type]));
        PortableRoundTrip.Check(region, bytes);
        Assert.Throws<InvalidDataException>(() => PortableRegionGraph.Read(bytes, default));
        Assert.Null(OperationNames.Onnx("", kind.ToString()));

        var expected = x.Select(v => (float)reference(kind, v)).ToArray();
        Verify(OrtRegionBackend.Cpu(1), default);
        if (OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("INFINITEGPU_TEST_DML_ADAPTER") is { } adapter)
            Verify(OrtRegionBackend.DirectML(int.Parse(adapter, System.Globalization.CultureInfo.InvariantCulture)),
                new(Processor.Gpu, true));

        void Verify(IRegionBackend backend, ExecutionPolicy policy)
        {
            var calibration = RegionCalibration.Measure([new(backend, 8 << 20)], policy, default, region);
            Assert.Equal(2, calibration.Measurements.Length);
            if (backend.Target.Processor == Processor.Gpu && calibration.Measurements.Any(p => !p.Supported))
            {
                log.WriteLine("{0} excluded by strict GPU probes.", kind);
                return;
            }
            Assert.All(calibration.Measurements, sample => Assert.True(sample.Supported));
            var result = calibration.CreatePlanner().Execute(region, [MemoryMarshal.AsBytes(x.AsSpan()).ToArray()], policy, default);
            Assert.Equal(backend.Target, result.Target);
            Assert.All(result.Placements, p => Assert.Equal(backend.Target, p.Target));
            var actual = MemoryMarshal.Cast<byte, float>(Assert.Single(result.Tensors));
            Assert.Equal(x.Length, actual.Length);
            double worst = 0;
            for (int i = 0; i < x.Length; ++i)
            {
                if (expected[i].Equals(actual[i])) continue;
                double error = Math.Abs((double)expected[i] - actual[i]);
                double scale = Math.Max(1e-32, Math.Abs(expected[i]));
                Assert.True(float.IsFinite(expected[i]) && error <= 8e-6 * scale,
                    $"{backend.Target} {kind}({x[i]}) expected {expected[i]}, received {actual[i]}.");
                worst = Math.Max(worst, error / scale);
            }
            log.WriteLine("{0} {1} values on {2}, highest relative error {3:g4} (scale floor 1e-32).",
                x.Length, kind, backend.Target, worst);
        }
    }
}
