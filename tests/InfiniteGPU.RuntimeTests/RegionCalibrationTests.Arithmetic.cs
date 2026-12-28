using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.Delegation;
using Xunit;

namespace InfiniteGPU.RuntimeTests;

public sealed partial class RegionCalibrationTests
{
    [Fact]
    public void ArithmeticDiscoveryUsesTheFiveActualCpuKernelsAndHonorsConsent()
    {
        var cpu = new Instrumented(Processor.Cpu);
        var gpu = new Instrumented(Processor.Gpu);
        var npu = new Instrumented(Processor.Npu);
        RegionHardware[] devices = [new(cpu, Budget), new(gpu, Budget), new(npu, Budget)];
        var profile = RegionCalibration.MeasureArithmetic(devices, new(null, false), TimeSpan.FromSeconds(45), default);
        Assert.NotNull(profile);
        Assert.True(profile.Valid);
        Assert.Empty(profile.Gpu);
        Assert.Empty(profile.Npu);
        Assert.Equal(0, gpu.Compiles + npu.Compiles);
        Assert.Equal(10, cpu.Compiles);
        Assert.Equal(cpu.Compiles, cpu.Disposals);
        Assert.Equal(["Attention", "Conv", "ConvTranspose", "Gemm", "MatMul"],
            profile.Cpu.Select(t => t.Operation).Order(StringComparer.Ordinal).ToArray());
        foreach (var sample in profile.Cpu)
        {
            Assert.True(sample.SmallRun > sample.Dispatch && sample.LargeRun > sample.Dispatch);
            var family = Enum.Parse<OperationKind>(sample.Operation);
            foreach (int side in new[] { 8, family is OperationKind.Gemm or OperationKind.MatMul ? MatrixCalibration.Dimension : 128 })
            {
                var program = new CalibrationProbe(new(family, ScalarType.Float32), side).Program;
                var hint = PortableRegionGraph.Describe(program, global::InfiniteGPU.Formats.Onnx.RegionModel.Compile(program, default));
                Assert.Equal(side == 8 ? sample.SmallWork : sample.LargeWork, hint.Operations);
                Assert.Equal(hint.Operations, hint.Arithmetic[sample.Operation]);
                Assert.True(hint.Arithmetic.Fits(hint.Operations));
                Assert.False(hint.Arithmetic.Fits(hint.Operations - 1));
            }
        }
        log.WriteLine("CPU verified both workloads of all five FP32 families. No GPU or NPU invocation.");
    }

    [Fact]
    public void ArithmeticDiscoveryRefusesMissingObservationAndStopsOnCancellation()
    {
        var cpu = new Instrumented(Processor.Cpu);
        var gpu = new Instrumented(Processor.Gpu) { MissingObservation = true };
        var npu = new Instrumented(Processor.Npu);
        var profile = RegionCalibration.MeasureArithmetic(
            [new(cpu, Budget), new(gpu, Budget), new(npu, 1)], Automatic, TimeSpan.FromSeconds(45), default)!;
        Assert.True(profile.Valid);
        Assert.Equal(OnnxTimingsDto.MaximumFamilies, profile.Gpu.Length);
        Assert.Equal(10, gpu.Compiles);
        Assert.Equal(0, npu.Compiles);
        Assert.All(profile.Gpu.Concat(profile.Npu), row =>
        {
            Assert.Equal(0, row.SmallRun + row.LargeRun);
            var work = default(Fp32Workload).Add(row.Operation, row.SmallWork);
            Assert.Equal(double.PositiveInfinity, RegionCalibration.EstimateSeconds(work, [row],
                row.SmallWork, 20, 1e12, .005, 0, true));
        });

        using var cts = new CancellationTokenSource();
        var stopped = new Instrumented(Processor.Cpu) { CancelOnRun = cts };
        Assert.Throws<OperationCanceledException>(() => RegionCalibration.MeasureArithmetic(
            [new(stopped, Budget), new(gpu, Budget)], Automatic, TimeSpan.FromSeconds(45), cts.Token));
        Assert.Equal(1, stopped.Compiles);
        Assert.Equal(1, stopped.Disposals);
        Assert.Equal(10, gpu.Compiles);
        Assert.Throws<ArgumentException>(() => RegionCalibration.MeasureArithmetic(
            [new(cpu, 1), new(cpu, 1)], Automatic, TimeSpan.FromSeconds(5), default));
        Assert.Throws<ArgumentOutOfRangeException>(() => RegionCalibration.MeasureArithmetic(
            [new(cpu, Budget)], Automatic, TimeSpan.Zero, default));
    }

    [Fact]
    public void ArithmeticEstimateChargesOneSetupAndCopiesPlusUnmeasuredWork()
    {
        KernelTiming matrix = new("MatMul", 100, 10000, 105, 3005, 8000, 5, .5);
        KernelTiming conv = new("Conv", 100, 10000, 205, 4005, 6000, 5, .25);
        var work = new Fp32Workload(10000, 0, 100, 0, 0);
        // 3000 + 200 ticks of arithmetic, 8005 setup and dispatch, 500 for staging,
        // and 10 ticks for the residual 100 scalar operations at 100 Mops/s.
        double estimate = RegionCalibration.EstimateSeconds(work, [matrix, conv], 10200, 1000, 1e8, .03, .02, true);
        Assert.Equal(11715d / TimeSpan.TicksPerSecond, estimate, 12);
        Assert.Equal(10200 / 1e8 + .03 + .02, RegionCalibration.EstimateSeconds(
            default, [matrix, conv], 10200, 1000, 1e8, .03, .02, true), 12);
        Assert.Equal(.35, RegionCalibration.EstimateSeconds(
            work, [], 10200, 1000, 1e8, .03, .02, false, .3), 12);
        Assert.Equal(double.PositiveInfinity, RegionCalibration.EstimateSeconds(
            work, [conv with { SmallRun = 0 }], 10200, 1000, 1e8, .03, .02, true));
        Assert.True(double.IsFinite(RegionCalibration.EstimateSeconds(
            work, [conv with { SmallRun = 0 }], 10200, 1000, 1e8, .03, .02, false)));
        Assert.True(double.IsFinite(RegionCalibration.EstimateSeconds(
            work, [conv with { LargeRun = 0 }], 10200, 1000, 1e8, .03, .02, true)));
    }

    [Fact]
    public void AcceleratorTimingDoesNotExtendATrivialMeasurementAfterALargeFailure()
    {
        KernelTiming tiny = new("Conv", 100, 10000, 205, 0, 60, 0, .25);
        Assert.Equal(205, tiny.Sample(100, true).Run);
        Assert.Equal(0, tiny.Sample(101, true).Run);
        Assert.Equal(205, tiny.Sample(101, false).Run);
        Assert.Equal(205, (tiny with { LargeRun = 4005 }).Sample(101, true).Run);
        var work = new Fp32Workload(0, 0, 101, 0, 0);
        Assert.Equal(double.PositiveInfinity, RegionCalibration.EstimateSeconds(
            work, [tiny], 101, 1000, 1e8, .03, .02, true));
        Assert.True(double.IsFinite(RegionCalibration.EstimateSeconds(
            work, [tiny], 101, 1000, 1e8, .03, .02, false)));
    }

    [Fact]
    public void TimingMessagesAreBoundedAndFamilyTotalsCannotWrap()
    {
        KernelTiming first = new("Gemm", 4, 1024, 120, 450, 120, 11, .2);
        var good = new OnnxTimingsDto([first], [], []);
        Assert.True(good.Valid);
        Assert.False((good with { Cpu = [] }).Valid);
        Assert.False((good with { Cpu = [first, first] }).Valid);
        Assert.False((good with { Gpu = [first with { Operation = "arbitrary" }] }).Valid);
        Assert.False((good with { Npu = [first with { CopyPerByte = double.NaN }] }).Valid);
        Assert.False((first with { Dispatch = 120 }).Valid);
        Assert.False((first with { SmallWork = 1024 }).Valid);
        Assert.False((first with { LargeWork = -1 }).Valid);
        var full = new Fp32Workload(long.MaxValue, 0, 0, 0, 0);
        Assert.True(full.Fits(long.MaxValue));
        Assert.False((full with { Conv = 1 }).Fits(long.MaxValue));
        Assert.False((full with { Conv = -1 }).Fits(long.MaxValue));
        Assert.Throws<OverflowException>(() => full.Add("MatMul", 1));
    }
}
