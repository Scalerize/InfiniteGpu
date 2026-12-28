using System.Collections.Immutable;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Xunit;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class RegionAttemptTests
{
    private static readonly Region Model = new([new(ScalarType.Float32, [1])],
        [new(new TensorOperation(OperationKind.Add), [0, 0])], [1], 64);
    private static readonly ExecutionTarget Gpu = new(Processor.Gpu, "TestGPU", 1);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RejectionReportsTheSliceAndStableReasonWithoutLeakingNativeErrors(bool planned)
    {
        var gpu = new RejectedBackend();
        var cpu = OrtRegionBackend.Cpu(1);
        IRegionExecutor runtime = planned
            ? new RegionPlanner([new(gpu, 4096, _ => new RegionCost(1, 0, 0, 0, 0, 0)),
                new(cpu, 4096, _ => new RegionCost(2, 0, 0, 0, 0, 0))])
            : new RegionRuntime([gpu, cpu]);
        var result = runtime.Execute(Model, [BitConverter.GetBytes(2.5f)], new(null, true), default);
        Assert.Equal(5f, BitConverter.ToSingle(Assert.Single(result.Tensors)));
        var selected = cpu.Bind(Model).Target;
        Assert.Equal(Processor.Cpu, selected.Processor);
        Assert.Equal("ManagedCpu", selected.Provider);
        Assert.Equal(selected, result.ObservedTarget);
        Assert.Equal(Gpu, Assert.Single(result.Unavailable));
        Assert.Collection(result.Attempts, failed =>
        {
            Assert.Equal(RegionOutcome.PlacementNotVerified, failed.Outcome);
            Assert.Equal(Gpu, failed.Planned);
            Assert.Equal(Processor.Unverified, failed.Observed.Processor);
            Assert.Equal(0, failed.InputBytes + failed.OutputBytes);
            Assert.Equal(TimeSpan.Zero, failed.Execution);
            Assert.DoesNotContain("private-input", failed.ToString());
        }, success =>
        {
            Assert.Equal(RegionOutcome.Executed, success.Outcome);
            Assert.Equal(RegionPhase.Inference, success.Phase);
            Assert.Equal(selected, success.Planned);
            Assert.Equal(selected, success.Observed);
            Assert.Equal(0, success.FirstStep);
            Assert.Equal(1, success.StepCount);
            Assert.Equal(4, success.InputBytes);
            Assert.Equal(4, success.OutputBytes);
            Assert.True(success.Compilation >= TimeSpan.Zero && success.Execution > TimeSpan.Zero);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnUnverifiedOrMismatchedAdapterCannotSupplyDeviceEvidence(bool mismatched)
    {
        var runtime = new RegionRuntime([new UnknownBackend(mismatched ? Gpu with { Index = 2 } : null)]);
        var result = runtime.Execute(Model, [BitConverter.GetBytes(1f)], new(null, true), default);
        var attempt = Assert.Single(result.Attempts);
        Assert.Equal(Gpu, attempt.Planned);
        Assert.Equal(Processor.Unverified, attempt.Observed.Processor);
        Assert.Equal(Processor.Unverified, result.ObservedTarget.Processor);
        Assert.Equal(RegionOutcome.Executed, attempt.Outcome);
    }

    [Fact]
    public void AGenericAcceleratorIsOnlyReachableForAnExplicitLocalDiagnostic()
    {
        var unknown = new UnknownBackend(null) { Target = new(Processor.Unverified, "Generic") };
        var runtime = new RegionRuntime([unknown]);
        byte[][] data = [BitConverter.GetBytes(2f)];
        Assert.Throws<NotSupportedException>(() => runtime.Execute(Model, data, new(null, true), default));
        var result = runtime.Execute(Model, data, new(Processor.Unverified, true), default);
        Assert.Equal(Processor.Unverified, result.ObservedTarget.Processor);
        Assert.Equal(4f, BitConverter.ToSingle(Assert.Single(result.Tensors)));
        var training = new Region([Model.Values[0]], Model.Steps, Model.Outputs, 64) { Phase = RegionPhase.Forward };
        Assert.Throws<NotSupportedException>(() =>
            runtime.Execute(training, data, new(Processor.Unverified, true), default));
    }

    [Fact]
    public void CacheHitsRetainEvidenceAndNeverCrossPhase()
    {
        using var session = new OrtRegionSession(OrtRegionBackend.Cpu(1), 4, 4096);
        var runtime = new RegionRuntime([session]);
        foreach (var phase in new[] { RegionPhase.Forward, RegionPhase.Backward, RegionPhase.Forward })
        {
            var graph = new Region([Model.Values[0]], Model.Steps, Model.Outputs, 64) { Phase = phase };
            var result = runtime.Execute(graph, [BitConverter.GetBytes(1f)], default, default);
            Assert.Equal(session.Target, result.ObservedTarget);
            Assert.Equal(phase, Assert.Single(result.Attempts).Phase);
        }
        Assert.Equal(1, session.CacheHits);
        Assert.Equal(2, session.CachedPrograms);
    }

    private sealed class RejectedBackend : IRegionBackend
    {
        public ExecutionTarget Target => Gpu;
        public ICompiledRegion Compile(Region graph, CancellationToken ct) =>
            throw new RegionUnavailableException(Gpu, new Exception("private-input"), RegionOutcome.PlacementNotVerified);
    }

    private sealed class UnknownBackend(ExecutionTarget? observed) : IRegionBackend, ICompiledRegion
    {
        public ExecutionTarget Target { get; init; } = Gpu;
        public ExecutionTarget? ObservedTarget => observed;
        public ICompiledRegion Compile(Region graph, CancellationToken ct) => this;
        public ImmutableArray<byte[]> Run(IReadOnlyList<byte[]> inputs, CancellationToken ct) =>
            [BitConverter.GetBytes(BitConverter.ToSingle(inputs[0]) * 2)];
        public void Dispose() { }
    }
}
