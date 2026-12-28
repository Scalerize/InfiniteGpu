using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.Delegation;
using InfiniteGPU.Runtime.OnnxRuntime;
using Onnx;
using Xunit;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed partial class RegionDelegationTests
{
    [Theory]
    [InlineData(RegionPhase.Inference)]
    [InlineData(RegionPhase.Forward)]
    [InlineData(RegionPhase.Backward)]
    public async Task MixedKernelsReserveAllGrantsAndReturnLiveResultsExactlyOnce(RegionPhase phase)
    {
        const int budget = 1 << 20;
        var square = new TensorSpec(ScalarType.Float32, [2, 2]);
        var region = new Region([square, square],
            [new(new TensorOperation(OperationKind.MatMul), [0, 1]),
             new(new SpecialArithmetic(OperationKind.CopySign), [2, 1]),
             new(new SpecialArithmetic(OperationKind.CopySign), [3, 0]),
             new(new TensorOperation(OperationKind.Neg), [4])], [5, 2, 3], budget) { Phase = phase };
        var x = MemoryMarshal.AsBytes(new float[] { 1, 2, 3, 4 }.AsSpan()).ToArray();
        var y = MemoryMarshal.AsBytes(new float[] { -1, 1, 1, -2 }.AsSpan()).ToArray();
        var runtime = new RegionRuntime([OrtRegionBackend.Cpu(1)]);
        var cache = new RegionGraphCache();
        var grants = new List<int>();

        Task<RegionResult> Execute(int count, decimal cost) => RegionBatch.ExecuteAsync(region, [x, y],
            cache, count, budget, 0.25m, cost, (part, inputs, package, token) =>
            {
                grants.Add(part.Steps.Length);
                Assert.Equal(phase, part.Phase);
                var graph = ModelProto.Parser.ParseFrom(package.Graph);
                Assert.Equal(grants.Count == 2, RegionModel.IsCpuProgram(graph));
                if (!part.RequiresManaged)
                    return Task.FromResult(runtime.Execute(part, inputs, new(Processor.Cpu, false), token));
                var received = RegionModel.ReadCpu(graph, package.Graph, budget, token);
                Assert.Equal(phase, received.Phase);
                return Task.FromResult(RegionRuntime.ManagedOnly.Execute(
                    received, inputs, new(Processor.Cpu, false), token));
            }, default);

        await Assert.ThrowsAsync<RegionLimitException>(() => Execute(2, 0.75m));
        await Assert.ThrowsAsync<RegionLimitException>(() => Execute(3, 0.74m));
        Assert.Empty(grants);
        var actual = await Execute(3, 0.75m);
        Assert.Equal([1, 2, 1], grants);
        Assert.Equal(new float[] { -1, -3, -1, -5 }, Values(0));
        Assert.Equal(new float[] { 1, -3, 1, -5 }, Values(1));
        Assert.Equal(new float[] { -1, 3, 1, -5 }, Values(2));
        float[] Values(int index) => MemoryMarshal.Cast<byte, float>(actual.Tensors[index].AsSpan()).ToArray();
    }
}
