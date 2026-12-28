using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Xunit;
using TensorRegion = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class RegionTrainingCalibrationTests
{
    private static readonly KernelTiming Matrix = new("MatMul", 1024, 8192, 120, 330, 160, 20, .04);
    private static readonly KernelTiming Spatial = Matrix with { Operation = "Conv" };
    private static readonly Fp32Workload Product = new(MatMul: 2000, Gemm: 0, Conv: 0, ConvTranspose: 0, Attention: 0);

    [Fact]
    public void PhasesAreIndependentAndMustCoverEveryMeasuredFamily()
    {
        var proof = new TrainingRegionTimingsDto(
            new([Matrix, Spatial], [Spatial, Matrix], [Matrix]), new([Matrix], [], [Matrix]));
        Assert.True(proof.Valid);
        Assert.True(proof.Covers("forward", "gpu", Product with { Conv = 5 }));
        Assert.False(proof.Covers("forward", "npu", Product with { Conv = 5 }));
        Assert.True(proof.Covers("backward", "npu", Product));
        Assert.False(proof.Covers("backward", "gpu", Product));
        Assert.False(proof.Covers("backward", "npu", default));
        Assert.False(proof.Covers("backward", "npu", Product with { Conv = -1 }));
        Assert.False(proof.Covers("inference", "npu", Product));
        Assert.False(proof.Covers("backward", "automatic", Product));
        Assert.False(new TrainingRegionTimingsDto(null, null).Valid);
        foreach (var bad in new KernelTiming[][] {
            [Matrix, Matrix], [Spatial], [Matrix with { LargeWork = 8000 }],
            [Matrix with { SmallRun = 0 }], [Matrix with { LargeRun = 0 }]
        })
        {
            var rejected = new TrainingRegionTimingsDto(new([Matrix], bad, []), null);
            Assert.False(rejected.Valid);
            Assert.False(rejected.Covers("forward", "gpu", Product));
        }
    }

    [Fact]
    public void DoesNotInheritInferencePermissionsOrExceedAvailableMemory()
    {
        var cpu = OrtRegionBackend.Cpu(1);
        var gpu = OrtRegionBackend.DirectML(0);
        var devices = new RegionHardware[] { new(cpu, 8 << 20), new(gpu, 8 << 20) };
        var snapshot = RegionCalibration.MeasureTraining(devices, new(null, false),
            TimeSpan.FromSeconds(30), default);
        Assert.NotNull(snapshot);
        var timings = snapshot.Timings;
        Assert.True(timings.Valid);
        Assert.Equal(5, timings.Forward!.Cpu.Length);
        Assert.Equal(4, timings.Backward!.Cpu.Length);
        Assert.Empty(timings.Forward.Gpu);
        Assert.Empty(timings.Backward.Gpu);
        Assert.Throws<InvalidOperationException>(() => gpu.WithTraining(snapshot));
        timings.Forward.Cpu[0] = default;
        Assert.True(snapshot.Timings.Valid);
        Assert.Null(RegionCalibration.MeasureTraining([new(cpu, 16)], new(null, true),
            TimeSpan.FromSeconds(2), default));
        Assert.Throws<OperationCanceledException>(() =>
            RegionCalibration.MeasureTraining(devices, default, TimeSpan.FromSeconds(1), new(true)));
        Assert.Throws<ArgumentException>(() => RegionCalibration.MeasureTraining(
            [new(cpu, 4096), new(cpu, 4096)], default, TimeSpan.FromSeconds(1), default));
    }

    [Fact]
    public void VerifiedDirectMlPhasesExecuteOnTheMeasuredAdapterAndKeepStateOnCpu()
    {
        if (!OperatingSystem.IsWindows() ||
            Environment.GetEnvironmentVariable("INFINITEGPU_TEST_DML_ADAPTER") is not { } adapter) return;
        var cpu = OrtRegionBackend.Cpu(1);
        var gpu = OrtRegionBackend.DirectML(int.Parse(adapter));
        var measured = RegionCalibration.MeasureTraining(
            [new(cpu, 8 << 20), new(gpu, 8 << 20)], new(null, true), TimeSpan.FromMinutes(2), default);
        Assert.NotNull(measured);
        var qualified = gpu.WithTraining(measured);
        Assert.Throws<InvalidOperationException>(() => OrtRegionBackend.DirectML(int.Parse(adapter)).WithTraining(measured));
        using var session = new OrtRegionSession(qualified, 4, 1 << 20);
        Assert.False(TrainingPhasePolicy.Allows(Processor.Gpu, qualified.Training, TrainingCapabilities.WeightUpdate));
        Assert.False(TrainingPhasePolicy.Allows(Processor.Gpu, TrainingCapabilities.Checkpoint, TrainingCapabilities.Checkpoint));
        Assert.True(measured.Timings.Covers("forward", "gpu", Product));
        Assert.True(measured.Timings.Covers("backward", "gpu", Product));
        var matrix = new TensorSpec(ScalarType.Float32, [2, 2]);
        var inputs = new[] { Bytes(1, -2, 3, 0), Bytes(4, 0, 0, -1) };
        foreach (var phase in new[] { RegionPhase.Forward, RegionPhase.Backward })
        {
            var program = new TensorRegion([matrix, matrix],
                [new(new TensorOperation(OperationKind.MatMul), [0, 1])], [2], 4096) { Phase = phase };
            Assert.False(TrainingPhasePolicy.AllowsRegion(gpu, program));
            Assert.True(TrainingPhasePolicy.AllowsRegion(session, program));
            var result = new RegionRuntime([session]).Execute(program, inputs, new(Processor.Gpu, true), default);
            Assert.Equal(Processor.Gpu, result.Target.Processor);
            Assert.Equal(Bytes(4, 2, 12, 0), Assert.Single(result.Tensors));
            var pointwise = new TensorRegion([matrix], [new(new TensorOperation(OperationKind.Neg), [0])],
                [1], 4096) { Phase = phase };
            Assert.False(TrainingPhasePolicy.AllowsRegion(session, pointwise));
        }
        Assert.Equal(2, session.CachedPrograms);

        static byte[] Bytes(params float[] values) => System.Runtime.InteropServices.MemoryMarshal
            .AsBytes(values.AsSpan()).ToArray();
    }
}
