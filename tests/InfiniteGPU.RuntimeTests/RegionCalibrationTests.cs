using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Xunit;
using Xunit.Abstractions;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed partial class RegionCalibrationTests(ITestOutputHelper log)
{
    private const int Budget = 8 << 20;
    private static readonly ExecutionPolicy Automatic = new(null, true);
    private static TensorSpec F(int size) => new(ScalarType.Float32, [size]);
    private static byte[] Floats(params float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
    private static Region Pair(int size = 4) => new([F(size), F(size)],
        [new(new TensorOperation(OperationKind.Add), [0, 1]), new(new TensorOperation(OperationKind.Relu), [2])],
        [3], Budget);
    private static Region Unary(OperationKind op, int size = 4, ScalarType type = ScalarType.Float32) =>
        new([new TensorSpec(type, [size])], [new(new TensorOperation(op), [0])], [1], Budget);

    [Fact]
    public void NativeImplementationsShareConsentMemoryAndLatencyRanking()
    {
        RegionCandidate cpu = new(new(Processor.Cpu, "cpu"), new(150, 0, 0, 0, 0, 5), 64, 64);
        RegionCandidate gpu = new(new(Processor.Gpu, "gpu"), new(30, 20, 10, 4, 8, 100), 64, 72);
        RegionCandidate npu = new(new(Processor.Npu, "npu"), new(1, 0, 0, 0, 8, 0), 64, 71);
        RegionCandidate disabled = new(new(Processor.Unverified, "unknown"), default, 0, 0);
        RegionCandidate[] choices = [cpu, gpu, npu, disabled];
        Assert.Equal(cpu, RegionPlanner.Select(choices, default));
        Assert.Equal(gpu, RegionPlanner.Select(choices, Automatic));
        Assert.Equal(cpu, RegionPlanner.Select(choices, Automatic, 1));
        Assert.Null(RegionPlanner.Select(choices, new(Processor.Gpu, false)));
        Assert.Null(RegionPlanner.Select(choices, new(Processor.Npu, true)));
        Assert.Equal(gpu, RegionPlanner.Select(choices, new(Processor.Gpu, true), 1));
    }

    [Fact]
    public void CpuVerifiesThePortableProbeSetAndSuppliesThePlanner()
    {
        var cpu = OrtRegionBackend.Cpu(1);
        var calibration = RegionCalibration.Measure([new(cpu, Budget, 1024)], default, default);
        Assert.Equal(Enum.GetValues<OperationKind>().Length,
            calibration.Measurements.Select(m => m.Operation).Distinct().Count());
        log.WriteLine("CPU probes verified {0} / {1}", calibration.Measurements.Count(m => m.Supported),
            calibration.Measurements.Length);
        Assert.All(calibration.Measurements, sample =>
        {
            Assert.True(sample.Supported, sample.ToString());
            Assert.True(sample.Compilation.Ticks > 0 && sample.FirstRun.Ticks > 0 && sample.Run.Ticks > 0);
            Assert.True(sample.HostCopy.Ticks > 0 && sample.Work > 0);
        });
        Assert.Contains(calibration.Measurements,
            m => m.Operation == OperationKind.Greater && m.DataType == ScalarType.Float32 &&
                m.OutputType == ScalarType.Bool && m.InputBytes == 8 * m.OutputBytes);
        var planner = calibration.CreatePlanner();
        var result = Run(planner, default);
        Assert.Equal(Processor.Cpu, result.Target.Processor);
        CheckPairPlacement(result, cpu);
        Assert.All(result.Placements, p =>
        {
            Assert.Equal(1024, p.Cost.WorkspaceBytes);
            Assert.True(p.Cost.ComputeTicks > 0 && p.Cost.TransferTicks > 0 && p.Cost.CompilationTicks > 0);
        });
        var mask = planner.Execute(Unary(OperationKind.Not, 3, ScalarType.Bool), [new byte[] { 1, 0, 1 }],
            default, default);
        Assert.Equal(new byte[] { 0, 1, 0 }, Assert.Single(mask.Tensors));
    }

    private sealed class DirectMLFactAttribute : FactAttribute
    {
        public DirectMLFactAttribute()
        {
            if (!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("INFINITEGPU_TEST_DML_ADAPTER") is null)
                Skip = "Set INFINITEGPU_TEST_DML_ADAPTER to a verified Windows adapter index.";
        }
    }

    [DirectMLFact]
    [Trait("Hardware", "DirectML")]
    public void ReversedSteppedSliceKeepsStrictGpuPlacementIfQualified()
    {
        var gpu = OrtRegionBackend.DirectML(int.Parse(Environment.GetEnvironmentVariable("INFINITEGPU_TEST_DML_ADAPTER")!,
            CultureInfo.InvariantCulture));
        var policy = new ExecutionPolicy(Processor.Gpu, true);
        var slice = new SliceOperation(2, [-1], [long.MinValue], [-1], [-2]);
        var program = new Region([new(ScalarType.Float32, [2, 4])], [new(slice, [0])], [1], Budget);
        var calibration = RegionCalibration.Measure([new(gpu, Budget)], policy, default, program);
        Assert.Equal(2, calibration.Measurements.Length);
        foreach (var m in calibration.Measurements)
        {
            Assert.Equal(gpu.Target, m.Target);
            log.WriteLine("{0} · {1} bytes · {2}", m.Operation, m.InputBytes, m.Status);
        }
        if (calibration.Measurements.Any(m => !m.Supported)) return;
        var result = calibration.CreatePlanner().Execute(program, [Floats(0, 1, 2, 3, 4, 5, 6, 7)], policy, default);
        Assert.Equal(gpu.Target, result.Target);
        Assert.All(result.Placements, p => Assert.Equal(gpu.Target, p.Target));
        Assert.Equal(Floats(3, 1, 7, 5), Assert.Single(result.Tensors));
        log.WriteLine("All four reversed slice values matched exactly under the GPU reservation.");
    }

    [DirectMLFact]
    [Trait("Hardware", "DirectML")]
    public void ChannelStatisticsUseTheRequestedGpuOrReportMissingSupport()
    {
        var gpu = OrtRegionBackend.DirectML(int.Parse(Environment.GetEnvironmentVariable("INFINITEGPU_TEST_DML_ADAPTER")!,
            CultureInfo.InvariantCulture));
        var policy = new ExecutionPolicy(Processor.Gpu, true);
        foreach (int groups in new[] { 0, 2 })
        {
            var (program, inputs, expected) = ChannelNormalizationTests.Sample(groups, 21);
            var calibration = RegionCalibration.Measure([new(gpu, Budget)], policy, default, program);
            Assert.Equal(2, calibration.Measurements.Length);
            foreach (var m in calibration.Measurements)
            {
                Assert.Equal(gpu.Target, m.Target);
                log.WriteLine("{0} · {1} bytes · {2}", m.Operation, m.InputBytes, m.Status);
            }
            if (calibration.Measurements.Any(m => !m.Supported)) continue;
            var result = calibration.CreatePlanner().Execute(program, inputs, policy, default);
            Assert.Equal(gpu.Target, result.Target);
            Assert.All(result.Placements, p => Assert.Equal(gpu.Target, p.Target));
            ChannelNormalizationTests.Compare(expected, Assert.Single(result.Tensors), 2e-5f);
            log.WriteLine("Verified {0} FP32 values on the requested adapter.", expected.Length);
        }
    }

    [DirectMLFact]
    [Trait("Hardware", "DirectML")]
    public void ComposedOperationsAreQualifiedOnTheSelectedGpuOnly()
    {
        var gpu = OrtRegionBackend.DirectML(int.Parse(Environment.GetEnvironmentVariable("INFINITEGPU_TEST_DML_ADAPTER")!,
            CultureInfo.InvariantCulture));
        var policy = new ExecutionPolicy(Processor.Gpu, true);
        OperationKind[] unary = [OperationKind.Rsqrt, OperationKind.Log2, OperationKind.Log10,
            OperationKind.Trunc, OperationKind.Frac];
        RegionStep[] steps = [.. unary.Select(op => new RegionStep(new TensorOperation(op), [0])),
            new(new ScaledAddition(OperationKind.AddCMul, -.5f), [0, 1, 2]),
            new(new ScaledAddition(OperationKind.AddCDiv, -.5f), [0, 1, 2]),
            new(new TensorOperation(OperationKind.Lerp), [0, 1, 2]),
            new(new TensorOperation(OperationKind.Deg2Rad), [0]),
            new(new TensorOperation(OperationKind.Rad2Deg), [0]),
            new(new TensorOperation(OperationKind.LogSigmoid), [0]),
            new(new TensorOperation(OperationKind.Sinc), [0]),
            new(new TensorOperation(OperationKind.Log1P), [0]),
            new(new TensorOperation(OperationKind.ExpM1), [0]),
            new(new LogOdds(.125f), [0]),
            new(new TensorOperation(OperationKind.XLogY), [1, 0]),
            new(new TensorOperation(OperationKind.XLog1PY), [1, 0])];
        var region = new Region([F(4), F(4), F(4)], steps, [.. Enumerable.Range(3, steps.Length)], Budget);
        var calibration = RegionCalibration.Measure([new(gpu, Budget)], policy, default, region);
        Assert.Equal(2 * steps.Length, calibration.Measurements.Length);
        foreach (var m in calibration.Measurements)
        {
            log.WriteLine("{0} · {1} bytes · {2}", m.Operation, m.InputBytes, m.Status);
            Assert.Equal(gpu.Target, m.Target);
            Assert.True(m.Status is ProbeStatus.Verified or ProbeStatus.Unavailable);
        }
        Assert.Contains(calibration.Measurements, m => m.Supported);
        if (calibration.Measurements.Any(m => !m.Supported)) return;
        float[] x = [.25f, .875f, 2.125f, 8], y = [-1, 2, .125f, -2.5f], z = [-.25f, .5f, 1, 2];
        var result = calibration.CreatePlanner().Execute(region, [Floats(x), Floats(y), Floats(z)], policy, default);
        Assert.Equal(gpu.Target, result.Target);
        Assert.All(result.Placements, p => Assert.Equal(gpu.Target, p.Target));
        Assert.Equal(steps.Length, result.Tensors.Length);
        for (int i = 0; i < x.Length; ++i)
        {
            double a = x[i], b = y[i], c = z[i];
            double p = Math.Clamp(a, .125, .875);
            double[] expected = [1 / Math.Sqrt(a), Math.Log2(a), Math.Log10(a), Math.Truncate(a), a - Math.Truncate(a),
                a - .5 * b * c, a - .5 * b / c, a * (1 - c) + b * c,
                a * Math.PI / 180, a * 180 / Math.PI, -Math.Log(1 + Math.Exp(-a)), Math.Sin(Math.PI * a) / (Math.PI * a),
                Math.Log(1 + a), Math.Exp(a) - 1, Math.Log(p / (1 - p)), b * Math.Log(a), b * Math.Log(1 + a)];
            for (int j = 0; j < steps.Length; ++j)
            {
                var actual = MemoryMarshal.Cast<byte, float>(result.Tensors[j])[i];
                Assert.True(Math.Abs(actual - expected[j]) <= 2e-5 * (1 + Math.Abs(expected[j])),
                    $"{steps[j].Operation.Kind} expected {expected[j]}, got {actual}");
            }
        }
        log.WriteLine("All {0} FP32 values verified with a strict GPU reservation.", steps.Length * x.Length);
    }

    [DirectMLFact]
    [Trait("Hardware", "DirectML")]
    public void VerifiedGpuAndCpuCanBothPlanTheSameRegion()
    {
        var gpu = OrtRegionBackend.DirectML(int.Parse(Environment.GetEnvironmentVariable("INFINITEGPU_TEST_DML_ADAPTER")!,
            CultureInfo.InvariantCulture));
        var cpu = OrtRegionBackend.Cpu(1);
        var calibration = RegionCalibration.Measure([new(cpu, Budget), new(gpu, Budget)], Automatic, default, Pair());
        Assert.Equal(8, calibration.Measurements.Length);
        foreach (var sample in calibration.Measurements)
        {
            log.WriteLine(sample.ToString());
            Assert.True(sample.Supported, sample.ToString());
        }
        var planner = calibration.CreatePlanner();
        Assert.Equal(gpu.Target, Run(planner, new(Processor.Gpu, true)).Target);
        CheckPairPlacement(Run(planner, default), cpu);
        var automatic = Run(planner, Automatic);
        log.WriteLine("Automatic placement: {0}", string.Join(", ", automatic.Placements.Select(p => p.Target.Provider)));
        CheckPairPlacement(automatic, cpu, gpu.Target);
    }

    private static void CheckPairPlacement(RegionResult result, IRegionBackend cpu, ExecutionTarget? gpu = null)
    {
        var program = Pair();
        int[] last = RegionPlanner.LastUses(program);
        int next = 0;
        foreach (var placement in result.Placements)
        {
            Assert.Equal(next, placement.FirstStep);
            next += placement.StepCount;
            if (gpu.HasValue && placement.Target == gpu.Value) continue;
            var slice = Assert.IsType<RegionPlanner.Slice>(
                RegionPlanner.SliceOf(program, last, placement.FirstStep, next, default));
            Assert.Equal(cpu.Bind(slice.Program).Target, placement.Target);
        }
        Assert.Equal(program.Steps.Length, next);
    }

    private static RegionResult Run(RegionPlanner planner, ExecutionPolicy policy)
    {
        var result = planner.Execute(Pair(), [Floats(-3, 5, 1, 0), Floats(1, -3, 4, 1)], policy, default);
        // DirectML can produce -0 for a negative input to ReLU.
        Assert.Equal(new float[] { 0, 2, 5, 1 }, MemoryMarshal.Cast<byte, float>(Assert.Single(result.Tensors)).ToArray());
        return result;
    }

    [Fact]
    public void BooleanWhereBroadcastsEveryBranchAndInvalidBooleanBytesStillFail()
    {
        var cpu = OrtRegionBackend.Cpu(1);
        var mask = new TensorSpec(ScalarType.Bool, [2, 1]);
        var where = new Region([mask, new(ScalarType.Bool, [1, 3]), new(ScalarType.Bool, [])],
            [new(new TensorOperation(OperationKind.Where), [0, 1, 2])],
            [3], Budget);
        using var selection = cpu.Compile(where, default);
        var output = selection.Run([[1, 0], [1, 0, 1], [0]], default);
        Assert.Equal(new byte[] { 1, 0, 1, 0, 0, 0 }, output.Single());
        Assert.Equal(26L, where.TensorBytes);
        using var session = cpu.Compile(Unary(OperationKind.Not, 4, ScalarType.Bool), default);
        Assert.Throws<InvalidDataException>(() => session.Run([new byte[] { 0, 1, 2, 1 }], default));
    }

    [Fact]
    public void ConsentAndMemoryAreCheckedBeforeAnyProbeOrTask()
    {
        var gpu = new Instrumented(Processor.Gpu);
        var unknown = new Instrumented(Processor.Unverified);
        var cpu = new Instrumented(Processor.Cpu);
        var region = Unary(OperationKind.Relu);
        var denied = RegionCalibration.Measure([new(gpu, Budget), new(unknown, Budget), new(cpu, 1024, 513)],
            default, default, region);
        Assert.All(denied.Measurements, m => Assert.Equal(ProbeStatus.InsufficientMemory, m.Status));
        Assert.Throws<NotSupportedException>(denied.CreatePlanner);
        var strict = RegionCalibration.Measure([new(gpu, Budget), new(cpu, Budget)],
            new(Processor.Gpu, false), default, region);
        Assert.Empty(strict.Measurements);
        Assert.Equal(0, unknown.Compiles + cpu.Compiles + gpu.Compiles);

        var allowed = RegionCalibration.Measure([new(gpu, Budget), new(cpu, 1024, 512)], default, default, region);
        Assert.Single(allowed.Measurements, m => m.Supported && m.Target == cpu.Target);
        Assert.Equal(1, cpu.Compiles);
        var planner = allowed.CreatePlanner();
        Assert.Throws<NotSupportedException>(() =>
            planner.Execute(Unary(OperationKind.Relu, 65), [new byte[65 * sizeof(float)]], Automatic, default));
        Assert.Throws<NotSupportedException>(() =>
            planner.Execute(region, [Floats(0, 0, 0, 0)], new(Processor.Gpu, true), default));
        Assert.Equal(0, gpu.Compiles);
        Assert.Equal(1, cpu.Compiles);
        Assert.Equal(0, cpu.TaskRuns);
    }

    [Theory]
    [InlineData(Processor.Gpu, Fault.None, ProbeStatus.InsufficientMemory)]
    [InlineData(Processor.Npu, Fault.None, ProbeStatus.InsufficientMemory)]
    [InlineData(Processor.Gpu, Fault.Compile, ProbeStatus.Unavailable)]
    [InlineData(Processor.Npu, Fault.NonFinite, ProbeStatus.InvalidResult)]
    public void SmallSuccessDoesNotQualifyLargerWorkOnAnAccelerator(
        Processor processor, Fault largeFault, ProbeStatus expected)
    {
        var accelerator = new Instrumented(processor) { LargeReluFault = largeFault };
        var policy = new ExecutionPolicy(processor, true);
        var larger = Unary(OperationKind.Relu, 65);
        // Both actual workloads fit 1 KiB, but only the smaller probe fits that budget.
        var calibration = RegionCalibration.Measure(
            [new(accelerator, largeFault == Fault.None ? 1024 : Budget)], policy, default, larger);
        Assert.Equal(64, Assert.Single(calibration.Measurements, m => m.Supported).Work);
        Assert.Equal(expected, Assert.Single(calibration.Measurements, m => !m.Supported).Status);
        var planner = calibration.CreatePlanner();
        int compiles = accelerator.Compiles;
        Assert.Throws<NotSupportedException>(() =>
            planner.Execute(larger, [new byte[65 * sizeof(float)]], policy, default));
        Assert.Equal(compiles, accelerator.Compiles);
        Assert.Equal(0, accelerator.TaskRuns);
        var smaller = Unary(OperationKind.Relu, 64);
        var result = planner.Execute(smaller, [new byte[64 * sizeof(float)]], policy, default);
        Assert.Equal(accelerator.Target, result.Target);
        Assert.Equal(1, accelerator.TaskRuns);
    }

    [Theory]
    [InlineData(Processor.Gpu)]
    [InlineData(Processor.Npu)]
    public void TwoVerifiedSizesStillCoverIntermediateWork(Processor processor)
    {
        var accelerator = new Instrumented(processor);
        var policy = new ExecutionPolicy(processor, true);
        var task = Unary(OperationKind.Relu, 65);
        var calibration = RegionCalibration.Measure([new(accelerator, Budget)], policy, default, task);
        Assert.All(calibration.Measurements, sample => Assert.True(sample.Supported));
        var result = calibration.CreatePlanner().Execute(task, [new byte[65 * sizeof(float)]], policy, default);
        Assert.Equal(accelerator.Target, result.Target);
        Assert.Equal(1, accelerator.TaskRuns);
    }

    [Theory]
    [InlineData(Fault.Compile)]
    [InlineData(Fault.Run)]
    [InlineData(Fault.NonFinite)]
    [InlineData(Fault.Stale)]
    [InlineData(Fault.WrongExtent)]
    public void IncorrectSmallProbeDoesNotDisableOtherSizesOrOperations(Fault fault)
    {
        var backend = new Instrumented(Processor.Cpu) { SmallReluFault = fault };
        var calibration = RegionCalibration.Measure([new(backend, Budget)], default, default, Pair());
        var bad = Assert.Single(calibration.Measurements, m => !m.Supported);
        Assert.Equal(OperationKind.Relu, bad.Operation);
        Assert.Equal(64, bad.Work);
        Assert.Equal(fault is Fault.Compile or Fault.Run ? ProbeStatus.Unavailable : ProbeStatus.InvalidResult, bad.Status);
        var planner = calibration.CreatePlanner();
        Assert.Throws<NotSupportedException>(() => Run(planner, default));
        Assert.Equal(0, backend.TaskRuns);
        int size = 16384;
        var data = Enumerable.Repeat(1.25f, size).ToArray();
        var result = planner.Execute(Unary(OperationKind.Relu, size), [Floats(data)], default, default);
        Assert.Equal(Floats(data), Assert.Single(result.Tensors));
        Assert.Equal(1, backend.TaskRuns);
        Assert.Equal(backend.Compiles - (fault == Fault.Compile ? 1 : 0), backend.Disposals);
    }

    [Fact]
    public void AnUnverifiedBooleanRepresentationIsRejected()
    {
        var backend = new Instrumented(Processor.Cpu) { InvalidMask = true };
        var calibration = RegionCalibration.Measure([new(backend, Budget)], default, default,
            Unary(OperationKind.Not, 4, ScalarType.Bool));
        Assert.All(calibration.Measurements, m => Assert.Equal(ProbeStatus.InvalidResult, m.Status));
        Assert.Throws<NotSupportedException>(calibration.CreatePlanner);
    }

    [Fact]
    public void RejectingFusionLeavesBothConstituentSlicesAvailableWithoutReplayingData()
    {
        var backend = new Instrumented(Processor.Cpu) { RejectFusion = true };
        var calibration = RegionCalibration.Measure([new(backend, Budget)], default, default, Pair());
        Assert.Equal(16, backend.ProbeRuns);
        Assert.Equal(0, backend.TaskRuns);
        var result = Run(calibration.CreatePlanner(), default);
        Assert.Equal(backend.Target, Assert.Single(result.Unavailable));
        Assert.Equal(2, result.Placements.Length);
        Assert.Equal(2, backend.TaskRuns);
        Assert.Equal(6, backend.Disposals);
    }

    [Fact]
    public void AnyErrorAfterTheFirstTaskRunPropagatesWithoutTryingTheOtherDevice()
    {
        var first = new Instrumented(Processor.Cpu) { FailTaskRun = true };
        var second = new Instrumented(Processor.Gpu) { FailTaskRun = true };
        var planner = RegionCalibration.Measure([new(first, Budget), new(second, Budget)], Automatic, default, Pair())
            .CreatePlanner();
        Assert.Throws<RegionUnavailableException>(() => Run(planner, Automatic));
        Assert.Equal(1, first.TaskRuns + second.TaskRuns);
        Assert.Equal(first.Compiles + second.Compiles, first.Disposals + second.Disposals);
    }

    [Fact]
    public void CancellationReleasesTheCurrentSessionAndStopsDiscovery()
    {
        using var cancellation = new CancellationTokenSource();
        var backend = new Instrumented(Processor.Cpu) { CancelOnRun = cancellation };
        Assert.Throws<OperationCanceledException>(() =>
            RegionCalibration.Measure([new(backend, Budget)], default, cancellation.Token, Pair()));
        Assert.Equal(1, backend.Compiles);
        Assert.Equal(1, backend.ProbeRuns);
        Assert.Equal(1, backend.Disposals);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CorrectTensorsDoNotQualifyAnUnobservedOrMismatchedAccelerator(bool missing)
    {
        var backend = new Instrumented(Processor.Npu)
        {
            MissingObservation = missing, MismatchedObservation = !missing
        };
        var calibration = RegionCalibration.Measure([new(backend, Budget)], Automatic, default, Pair());
        Assert.All(calibration.Measurements, p => Assert.Equal(ProbeStatus.PlacementNotVerified, p.Status));
        Assert.Throws<NotSupportedException>(calibration.CreatePlanner);
        Assert.Equal(backend.Compiles, backend.Disposals);
    }

    public enum Fault { None, Compile, Run, NonFinite, Stale, WrongExtent }

    // Controlled CPU implementation for failure injection. DirectML is exercised separately, without a wrapper.
    private sealed class Instrumented(Processor processor) : IRegionBackend
    {
        public ExecutionTarget Target { get; } = new(processor, "instrumented");
        public Fault SmallReluFault { get; init; }
        public Fault LargeReluFault { get; init; }
        public bool RejectFusion { get; init; }
        public bool InvalidMask { get; init; }
        public bool MissingObservation { get; init; }
        public bool MismatchedObservation { get; init; }
        public bool FailTaskRun { get; init; }
        public CancellationTokenSource? CancelOnRun { get; init; }
        public int Compiles { get; private set; }
        public int TaskRuns { get; private set; }
        public int ProbeRuns { get; private set; }
        public int Disposals { get; private set; }

        public ICompiledRegion Compile(Region region, CancellationToken cancellation)
        {
            Compiles++;
            bool probe = region.Values[0].Dimensions.Length == 2;
            var fault = probe && region.Steps[0].Operation.Kind == OperationKind.Relu
                ? region.Values[0].Dimensions[0] == 8 ? SmallReluFault : LargeReluFault
                : Fault.None;
            if (fault == Fault.Compile || RejectFusion && region.Steps.Length > 1)
                throw new RegionUnavailableException(Target);
            return new Session(this, OrtRegionBackend.Cpu(1).Compile(region, cancellation), probe, fault);
        }

        private sealed class Session(Instrumented device, ICompiledRegion inner, bool probe, Fault fault) : ICompiledRegion
        {
            private byte[]? _first;
            public ExecutionTarget? ObservedTarget => device.MissingObservation ? null :
                device.MismatchedObservation ? inner.ObservedTarget : device.Target;

            public ImmutableArray<byte[]> Run(IReadOnlyList<byte[]> inputs, CancellationToken cancellation)
            {
                if (probe) device.ProbeRuns++;
                else device.TaskRuns++;
                if (fault == Fault.Run || !probe && device.FailTaskRun) throw new RegionUnavailableException(device.Target);
                var result = inner.Run(inputs, cancellation);
                device.CancelOnRun?.Cancel();
                if (device.InvalidMask) result[0][0] = 2;
                if (fault == Fault.NonFinite) MemoryMarshal.Cast<byte, float>(result[0])[0] = float.NaN;
                if (fault == Fault.WrongExtent) return [new byte[1]];
                if (fault == Fault.Stale) return [_first ??= result[0]];
                return result;
            }

            public void Dispose()
            {
                device.Disposals++;
                inner.Dispose();
            }
        }
    }
}
