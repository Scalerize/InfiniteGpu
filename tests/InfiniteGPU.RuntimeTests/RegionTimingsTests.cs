using System.Collections.Immutable;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using InfiniteGPU.TestHost;
using Xunit;

namespace InfiniteGPU.RuntimeTests;

public sealed class RegionTimingsTests
{
    private static readonly ExecutionTarget Cpu = new(Processor.Cpu, "ManagedCpu");
    private static readonly Runtime.TensorRegion Graph = new([new(ScalarType.Float32, [1])],
        [new(new TensorOperation(OperationKind.Identity), [0])], [1], 1024);

    [Fact]
    public void RepetitionsVerifyOutputAndPlacementBeforeReportingWarmTimes()
    {
        using var kernel = new Probe();
        var result = Measure(kernel);
        Assert.Equal(5, result.Samples);
        Assert.Equal(5, kernel.Calls);
        Assert.Equal(97L, result.CompileTicks);
        Assert.Equal(Graph.TensorBytes, result.TensorBytes);
        Assert.True(result.WarmTicks >= 0);
        Assert.True(result.ThreadBytes >= 0);
        using var wrong = new Probe(changeValue: true);
        using var moved = new Probe(changeTarget: true);
        Assert.Throws<InvalidDataException>(() => Measure(wrong));
        Assert.Throws<InvalidDataException>(() => Measure(moved));
    }

    [Fact]
    public void SlowInitialRunAndCancellationDoNotTriggerMoreWork()
    {
        using var kernel = new Probe();
        Assert.Equal(0, Measure(kernel, long.MaxValue).Samples);
        Assert.Throws<OperationCanceledException>(() => Measure(kernel, token: new(true)));
        Assert.Equal(0, kernel.Calls);
    }

    private static RegionTimings Measure(Probe kernel, long initial = 1, CancellationToken token = default) =>
        RegionTimings.Measure(kernel, Cpu, Graph, [BitConverter.GetBytes(1f)], [BitConverter.GetBytes(1f)],
            [], 97, initial, token);

    private sealed class Probe(bool changeValue = false, bool changeTarget = false) : ICompiledRegion
    {
        internal int Calls { get; private set; }
        public ExecutionTarget? ObservedTarget => changeTarget && Calls >= 2 ? null : Cpu;
        public ImmutableArray<byte[]> Run(IReadOnlyList<byte[]> inputs, CancellationToken cancellation)
        {
            Calls++;
            return [changeValue && Calls >= 2 ? BitConverter.GetBytes(2f) : inputs[0]];
        }
        public void Dispose() { }
    }
}
