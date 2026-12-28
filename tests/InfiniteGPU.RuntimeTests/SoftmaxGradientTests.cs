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

public sealed class SoftmaxGradientTests(ITestOutputHelper log)
{
    [Theory]
    [InlineData(OperationKind.SoftmaxGradient)]
    [InlineData(OperationKind.LogSoftmaxGradient)]
    public void LastAxisUsesASeparateRowSumAndReservesTheMaterializedWorkspace(OperationKind kind)
    {
        var matrix = new TensorSpec(ScalarType.Float32, [2, 4]);
        var op = new AxisOperation(kind, -1);
        Region Build(long bytes, RegionPhase phase = RegionPhase.Backward) =>
            new([matrix, matrix], [new(op, [0, 1])], [2], bytes) { Phase = phase };
        const long budget = (5 * 8 + 2) * sizeof(float) + sizeof(long);
        var region = Build(budget);
        Assert.Equal(budget, region.TensorBytes);
        Assert.Equal(32L, RegionWork.Estimate(region));
        Assert.Throws<InvalidDataException>(() => Build(budget - 1));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(op, [matrix, new(ScalarType.Float32, [2, 1])]));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(op, [matrix, new(ScalarType.Bool, [2, 4])]));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(op, [matrix]));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(new AxisOperation(kind, -3), [matrix, matrix]));
        var graph = RegionModel.Compile(region, default);
        PortableRoundTrip.Check(region, graph);
        Assert.Throws<InvalidDataException>(() => PortableRegionGraph.Read(graph, default));
        bool logarithm = kind == OperationKind.LogSoftmaxGradient;
        var output = Enumerable.Repeat(logarithm ? MathF.Log(.25f) : .25f, 8).ToArray();
        byte[][] data = [Bytes([1, -2, 3, -4, 2, 4, -3, -5]), Bytes(output)];
        var expected = logarithm
            ? Bytes([1.5f, -1.5f, 3.5f, -3.5f, 2.5f, 4.5f, -2.5f, -4.5f])
            : Bytes([.375f, -.375f, .875f, -.875f, .625f, 1.125f, -.625f, -1.125f]);
        using var cpu = OrtRegionBackend.Cpu(1).Compile(region, default);
        Assert.Equal(expected, Assert.Single(cpu.Run(data, default)));
        // An explicit ATen derivative is also usable as an inference operation.
        // Verifying that kernel on the GPU does not qualify a training phase.
        StrictGpuOracle.VerifyIfRequested(log, Build(budget, RegionPhase.Inference), data, [expected]);
    }

    [Theory]
    [InlineData(OperationKind.SoftmaxGradient)]
    [InlineData(OperationKind.LogSoftmaxGradient)]
    public void StandaloneDerivativeDoesNotQualifyDirectMLForTraining(OperationKind kind)
    {
        var matrix = new TensorSpec(ScalarType.Float32, [2, 4]);
        var region = new Region([matrix, matrix], [new(new AxisOperation(kind, -1), [0, 1])], [2], 4096)
            { Phase = RegionPhase.Backward };
        var gpu = OrtRegionBackend.DirectML(0);
        Assert.False(TrainingPhasePolicy.AllowsRegion(gpu, region.Phase));
        var failure = Assert.Throws<RegionUnavailableException>(() =>
        {
            using var unqualified = gpu.Compile(region, default);
        });
        Assert.Equal(RegionOutcome.UnsupportedPhase, failure.Reason);
    }

    private static byte[] Bytes(float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
}
