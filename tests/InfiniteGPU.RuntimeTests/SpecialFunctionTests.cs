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

public sealed class SpecialFunctionTests(ITestOutputHelper log)
{
    [Theory]
    [InlineData(OperationKind.ExpM1)]
    [InlineData(OperationKind.Log1P)]
    [InlineData(OperationKind.LogSigmoid)]
    [InlineData(OperationKind.Logit)]
    [InlineData(OperationKind.Logit, .125f)]
    [InlineData(OperationKind.Sinc)]
    [InlineData(OperationKind.Deg2Rad)]
    [InlineData(OperationKind.Rad2Deg)]
    [InlineData(OperationKind.XLogY)]
    [InlineData(OperationKind.XLog1PY)]
    [InlineData(OperationKind.LogAddExp)]
    [InlineData(OperationKind.LogAddExp2)]
    [InlineData(OperationKind.Hypot)]
    [InlineData(OperationKind.Heaviside)]
    [InlineData(OperationKind.FMin)]
    [InlineData(OperationKind.FMax)]
    public void AccuratelyPreservesSmallInputsAndDomainLimits(OperationKind kind, float? epsilon = null)
    {
        float[] x = [float.NegativeInfinity, -100, -2, -1, -.999f, -.5f, -1e-8f, -1e-6f, 0,
            1e-8f, 1e-6f, .25f, .75f, 1, 1.5f, 100, float.PositiveInfinity, float.NaN];
        bool binary = kind is OperationKind.XLogY or OperationKind.XLog1PY or
            >= OperationKind.LogAddExp and <= OperationKind.FMax;
        float[] factor = [1, 0, 0, 1, -2, .5f, -.75f, .5f, 0, 1, 1, 2, 0, 1, -.25f, .125f, -1, 0];
        var shape = new TensorSpec(ScalarType.Float32, [x.Length]);
        PortableOperation op = kind == OperationKind.Logit ? new LogOdds(epsilon) : new TensorOperation(kind);
        Region Build(long budget) => new(binary ? [shape, shape] : [shape],
            [new(op, binary ? [0, 1] : [0])], [binary ? 2 : 1], budget);
        var region = Build(4096);
        var bytes = RegionModel.Compile(region, default);
        var model = ModelProto.Parser.ParseFrom(bytes);
        var graph = model.Graph;
        Assert.Equal(18L, Assert.Single(model.OpsetImport).Version);
        Assert.Equal(graph.Node.Count * x.Length, RegionWork.Estimate(region));
        long stored = graph.Node.Sum(n => n.OpType is "IsNaN" or "IsInf" or "Equal" or "Less" or "Greater" or
            "And" or "Or" or "Not" ? x.Length : shape.Bytes)
            + graph.Initializer.Count * sizeof(float) + region.InputCount * shape.Bytes;
        Assert.Equal(stored, region.TensorBytes);
        Assert.Throws<InvalidDataException>(() => Build(stored - 1));
        PortableRoundTrip.Check(region, bytes);
        Assert.Throws<InvalidDataException>(() => PortableRegionGraph.Read(bytes, default));
        Assert.Null(OperationNames.Onnx("", kind.ToString()));

        static byte[] Data(float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
        var result = new RegionRuntime([OrtRegionBackend.Cpu(1)]).Execute(region,
            binary ? [Data(factor), Data(x)] : [Data(x)], default, default);
        var actual = MemoryMarshal.Cast<byte, float>(Assert.Single(result.Tensors));
        Assert.Equal(x.Length, actual.Length);
        for (int i = 0; i < x.Length; ++i)
        {
            double v = x[i], w = factor[i];
            double p = epsilon is { } e ? Math.Clamp(v, e, 1d - e) : v;
            float expected = (float)(kind switch
            {
                OperationKind.ExpM1 => Math.Exp(v) - 1,
                OperationKind.Log1P => Math.Log(1d + v),
                OperationKind.LogSigmoid => v < 0 ? v - Math.Log(1 + Math.Exp(v)) : -Math.Log(1 + Math.Exp(-v)),
                OperationKind.Logit => Math.Log(p / (1 - p)),
                OperationKind.Sinc => v == 0 ? 1 : Math.Sin(Math.PI * v) / (Math.PI * v),
                OperationKind.Deg2Rad => v * Math.PI / 180,
                OperationKind.Rad2Deg => v * 180 / Math.PI,
                OperationKind.XLogY or OperationKind.XLog1PY when double.IsNaN(v) => double.NaN,
                OperationKind.XLogY or OperationKind.XLog1PY when w == 0 => 0,
                OperationKind.XLogY => w * Math.Log(v),
                OperationKind.XLog1PY => w * Math.Log(1d + v),
                OperationKind.LogAddExp => Math.Log(Math.Exp(w) + Math.Exp(v)),
                OperationKind.LogAddExp2 => Math.Log2(Math.Pow(2, w) + Math.Pow(2, v)),
                OperationKind.Hypot => double.Hypot(w, v),
                OperationKind.Heaviside => w == 0 ? v : w > 0 ? 1 : 0,
                OperationKind.FMax => double.MaxNumber(w, v),
                OperationKind.FMin => double.MinNumber(w, v),
                _ => throw new InvalidOperationException()
            });
            double tolerance = kind is OperationKind.Log1P or OperationKind.ExpM1 or OperationKind.XLog1PY
                ? 2e-6 * Math.Abs(expected) : 2e-6 * (1 + Math.Abs(expected));
            Assert.True(expected.Equals(actual[i]) ||
                float.IsFinite(expected) && Math.Abs(expected - actual[i]) <= tolerance,
                $"{kind}({v}) expected {expected}, got {actual[i]}.");
        }
    }

    [Theory]
    [InlineData(OperationKind.LogAddExp)]
    [InlineData(OperationKind.LogAddExp2)]
    [InlineData(OperationKind.Hypot)]
    [InlineData(OperationKind.Heaviside)]
    [InlineData(OperationKind.FMin)]
    [InlineData(OperationKind.FMax)]
    public void BroadcastAndScaleRemainStableOnEachQualifiedTarget(OperationKind kind)
    {
        float[] x = [0, -1, 2000, -2000, 1e30f, 1e-25f];
        float[] y = [0, 1e-25f, -2000, 1e30f];
        var region = new Region([new(ScalarType.Float32, [6, 1]), new(ScalarType.Float32, [4])],
            [new(new TensorOperation(kind), [0, 1])], [2], 4096);
        byte[][] data = [MemoryMarshal.AsBytes(x.AsSpan()).ToArray(), MemoryMarshal.AsBytes(y.AsSpan()).ToArray()];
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
            var result = calibration.CreatePlanner().Execute(region, data, policy, default);
            var selected = backend.Bind(region).Target;
            Assert.Equal(backend.Target.Processor, selected.Processor);
            if (selected.Processor == Processor.Gpu) Assert.Equal(backend.Target, selected);
            Assert.Equal(selected, result.Target);
            Assert.All(result.Placements, p => Assert.Equal(selected, p.Target));
            var values = MemoryMarshal.Cast<byte, float>(Assert.Single(result.Tensors));
            Assert.Equal(24, values.Length);
            for (int i = 0; i < values.Length; ++i)
            {
                double a = x[i / 4], b = y[i % 4], hi = Math.Max(a, b), delta = Math.Abs(a - b);
                double expected = kind switch
                {
                    OperationKind.LogAddExp => hi + Math.Log(1 + Math.Exp(-delta)),
                    OperationKind.LogAddExp2 => hi + Math.Log2(1 + Math.Pow(2, -delta)),
                    OperationKind.Hypot => double.Hypot(a, b),
                    OperationKind.Heaviside => a == 0 ? b : a > 0 ? 1 : 0,
                    OperationKind.FMin => Math.Min(a, b),
                    _ => hi
                };
                double limit = kind is OperationKind.LogAddExp or OperationKind.LogAddExp2
                    ? 3e-6 * (1 + Math.Abs(expected)) : 3e-6 * Math.Abs(expected);
                Assert.True(Math.Abs(values[i] - expected) <= limit,
                    $"{kind}({a}, {b}) expected {expected}, got {values[i]} on {backend.Target}.");
            }
            log.WriteLine("{0} · {1} values verified on {2}.", kind, values.Length, backend.Target);
        }
    }

    [Theory]
    [InlineData(OperationKind.FMin)]
    [InlineData(OperationKind.FMax)]
    [InlineData(OperationKind.Heaviside)]
    public void ZeroTiesAndSelectionsRespectBothSignsInEitherOrder(OperationKind kind)
    {
        float[] x = [-0f, 0f, 0f, -0f, -0f, 1, -0f, -1, -0f, float.NaN, 0f, -0f];
        float[] y = [0f, -0f, 0f, -0f, 1, -0f, -1, -0f, float.NaN, -0f, -0f, float.NegativeInfinity];
        var input = new TensorSpec(ScalarType.Float32, [x.Length]);
        var region = new Region([input, input], [new(new TensorOperation(kind), [0, 1])], [2], 1024);
        static byte[] Data(float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
        // Avoid comparing NaN payload encodings for the Heaviside replacement.
        if (kind == OperationKind.Heaviside) x[8] = -1;
        var reference = new float[x.Length];
        for (int i = 0; i < reference.Length; i++)
            reference[i] = kind switch
            {
                OperationKind.FMin => float.MinNumber(x[i], y[i]),
                OperationKind.FMax => float.MaxNumber(x[i], y[i]),
                _ => x[i] == 0 ? y[i] : x[i] > 0 ? 1f : 0f
            };
        byte[][] data = [Data(x), Data(y)];
        byte[] expected = Data(reference);
        var result = new RegionRuntime([OrtRegionBackend.Cpu(1)]).Execute(region, data, default, default);
        Assert.Equal(expected, Assert.Single(result.Tensors));
        StrictGpuOracle.VerifyIfRequested(log, region, data, [expected]);
    }

    [Theory]
    [InlineData(OperationKind.LogAddExp)]
    [InlineData(OperationKind.LogAddExp2)]
    [InlineData(OperationKind.Hypot)]
    [InlineData(OperationKind.FloorDivide)]
    public void CompositeProbesRespectTheWorkspaceReserveBeforeCompilation(OperationKind kind)
    {
        var input = new TensorSpec(ScalarType.Float32, [128, 128]);
        var region = new Region([input, input], [new(new TensorOperation(kind), [0, 1])], [2], 2 << 20);
        Assert.InRange(region.TensorBytes, (1L << 20) + 1, 2L << 20);
        var cpu = OrtRegionBackend.Cpu(1);
        var limited = RegionCalibration.Measure([new(cpu, region.TensorBytes, 1)], default, default, region);
        Assert.Equal(ProbeStatus.Verified, limited.Measurements[0].Status);
        Assert.Equal(ProbeStatus.InsufficientMemory, limited.Measurements[1].Status);
        Assert.Equal(TimeSpan.Zero, limited.Measurements[1].Compilation);
        var sufficient = RegionCalibration.Measure([new(cpu, region.TensorBytes)], default, default, region);
        Assert.All(sufficient.Measurements, p => Assert.Equal(ProbeStatus.Verified, p.Status));
    }

    [Fact]
    public void RejectsUnrepresentableLogOddsParametersAndWrongShapes()
    {
        var logit = AtenOperations.Resolve("logit", "")!;
        var x = new TensorSpec(ScalarType.Float32, [2]);
        Assert.Throws<ArgumentOutOfRangeException>(() => new LogOdds(float.NaN));
        Assert.Throws<NotSupportedException>(() => AtenOperations.BindCall(logit, [x], new(new AtenNumber("eps", -.25))));
        Assert.Throws<NotSupportedException>(() => AtenOperations.BindCall(logit, [x], new(new AtenNumber("eps", .500001))));
        Assert.Throws<NotSupportedException>(() => AtenOperations.BindCall(logit, [x], new(new AtenNumber("eps", 1e-80))));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(new TensorOperation(OperationKind.XLog1PY),
            [x, new TensorSpec(ScalarType.Float32, [3])]));
    }
}
