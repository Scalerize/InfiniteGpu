using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Xunit;
using Xunit.Abstractions;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class IndexedPoolGradientTests(ITestOutputHelper log)
{
    private static readonly TensorSpec Source = new(ScalarType.Float32, [1, 1, 3, 3]);
    private static readonly TensorSpec Dy = new(ScalarType.Float32, [1, 1, 2, 2]);
    private static readonly TensorSpec Positions = new(ScalarType.Int64, [1, 1, 2, 2]);
    private static readonly IndexedPooling Index = new([2, 2], true);
    private static readonly IndexedPoolAdjoint Adjoint = new(Index);
    private static readonly RegionRuntime Cpu = new([OrtRegionBackend.Cpu(1)]);
    private static byte[] Raw<T>(params T[] data) where T : struct => MemoryMarshal.AsBytes(data.AsSpan()).ToArray();

    [Fact]
    public void RecomputingFixedWindowsChargesTheirWorkAndMemoryAndPreservesTieOrder()
    {
        var index = new IndexedPooling(new Pooling(OperationKind.MaxPool, [2, 2], [1, 1], [], []), true);
        var gradient = new IndexedPoolAdjoint(index);
        Region Build(long budget) => new([Dy, Source], [new(gradient, [0, 1])], [2], budget);
        var replay = Build(4096);
        var explicitGraph = new Region([Dy, Source], [new(index, [1]), new(gradient, [0, 1, 2])], [3], 4096);
        Assert.Equal(explicitGraph.TensorBytes, replay.TensorBytes);
        Assert.Equal(RegionWork.Estimate(explicitGraph), RegionWork.Estimate(replay));
        Assert.Throws<InvalidDataException>(() => Build(replay.TensorBytes - 1));
        Assert.Throws<InvalidDataException>(() => new Region([Dy, Source], [new(Adjoint, [0, 1])], [2], 4096));
        byte[] incoming = Raw(2f, -1, 4, 2);
        byte[] shared = Raw(0f, 0, 0, 0, 5, 0, 0, 0, 0);
        byte[] expected = Raw(0f, 0, 0, 0, 7, 0, 0, 0, 0);
        Assert.Equal(expected, Assert.Single(Cpu.Execute(replay, [incoming, shared], default, default).Tensors));
        byte[] equal = Raw(5f, 5, 5, 5, 5, 5, 5, 5, 5);
        Assert.Equal(Raw(2f, -1, 0, 4, 2, 0, 0, 0, 0),
            Assert.Single(Cpu.Execute(replay, [incoming, equal], default, default).Tensors));
        var key = ProbeKind.Of(replay, replay.Steps[0]);
        Assert.True(key.ReplayPool);
        var probe = new CalibrationProbe(key, 5);
        var (inputs, output) = probe.Data(7);
        Assert.Equal(2, inputs.Length);
        Assert.Equal(output, Assert.Single(Cpu.Execute(probe.Program, inputs, default, default).Tensors));
    }

    [Fact]
    public void RepeatedPositionsAccumulateAndTheDirectAndGeneratedCoordinatesAgree()
    {
        Region direct = new([Dy, Source, Positions], [new(Adjoint, [0, 1, 2])], [3], 4096);
        Region composed = new([Dy, Source], [new(Index, [1]), new(Adjoint, [0, 1, 2])], [3], 4096);
        byte[] source = Raw(0f, 0, 0, 0, 4, 0, 0, 0, 0);
        byte[] incoming = Raw(2f, -1, 4, 2);
        byte[] positions = Raw(4L, 4, 4, 4);
        byte[] expected = Raw(0f, 0, 0, 0, 7, 0, 0, 0, 0);
        Assert.Equal(expected, Assert.Single(Cpu.Execute(direct, [incoming, source, positions], default, default).Tensors));
        StrictGpuOracle.VerifyIfRequested(log, direct, [incoming, source, positions], [expected]);
        Assert.Equal(expected, Assert.Single(Cpu.Execute(composed, [incoming, source], default, default).Tensors));
        var layout = new IndexedPoolGradientLayout(Adjoint, Dy, Source, Positions);
        Assert.Equal(184, layout.Workspace);
        Assert.Equal(304, direct.TensorBytes);
        Assert.Equal(17, RegionWork.Estimate(direct));
        Assert.Throws<InvalidDataException>(() => new Region([Dy, Source, Positions], direct.Steps, [3], 303));
    }

    [Fact]
    public void RejectsWrongPlanesShapesTypesAndPositionsBeforeNativeCode()
    {
        Assert.Throws<InvalidDataException>(() => new IndexedPoolGradientLayout(Adjoint, Dy, Source, Dy));
        Assert.Throws<InvalidDataException>(() => new IndexedPoolGradientLayout(Adjoint, Source, Source, Positions));
        Assert.Throws<NotSupportedException>(() => new Region([Dy, Source, Source],
            [new(Index, [1]), new(Adjoint, [0, 2, 3])], [4], 4096));
        Region direct = new([Dy, Source, Positions], [new(Adjoint, [0, 1, 2])], [3], 4096);
        foreach (var positions in new[] { Raw(1L, 9, 3, 4), Raw(-1L, 3, 2, 2), Raw(0L, 1) })
            Assert.Throws<InvalidDataException>(() => direct.ValidateIndexedInputs(
                [new byte[Dy.Bytes], new byte[Source.Bytes], positions], default));
        Assert.Throws<OperationCanceledException>(() => direct.ValidateIndexedInputs(
            [new byte[Dy.Bytes], new byte[Source.Bytes], Raw(0L, 1, 2, 3)], new(true)));
    }
}
