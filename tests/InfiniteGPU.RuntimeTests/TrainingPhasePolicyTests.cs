using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Xunit;
using Region = InfiniteGPU.Runtime.TensorRegion;
using Capabilities = InfiniteGPU.Runtime.TrainingCapabilities;

namespace InfiniteGPU.RuntimeTests;

public sealed class TrainingPhasePolicyTests
{
    private const Capabilities Host = Capabilities.WeightUpdate | Capabilities.Checkpoint;
    private static readonly string First = new('a', 64);
    private static readonly string Second = new('b', 64);

    private sealed class Unqualified(Processor processor, Capabilities capabilities) : IRegionBackend
    {
        public ExecutionTarget Target { get; } = new(processor, "unqualified");
        public Capabilities Training { get; } = capabilities;
        public ICompiledRegion Compile(Region region, CancellationToken cancellation) =>
            throw new InvalidOperationException("An unauthorized backend was compiled.");
    }

    private static Region Program(RegionPhase phase) => new Region([new(ScalarType.Float32, [1])],
        [new(new TensorOperation(OperationKind.Neg), [0])], [1], 256) { Phase = phase };

    [Theory]
    [InlineData(RegionPhase.Forward)]
    [InlineData(RegionPhase.Backward)]
    public void RuntimeAndPlannerCheckThePhaseBeforeCompilation(RegionPhase phase)
    {
        var region = Program(phase);
        var cpu = OrtRegionBackend.Cpu(1);
        var gpu = new Unqualified(Processor.Gpu, Capabilities.Forward | Capabilities.Backward);
        var npu = new Unqualified(Processor.Npu, Capabilities.Forward | Capabilities.Backward);
        var mismatch = new Unqualified(Processor.Cpu,
            phase == RegionPhase.Forward ? Capabilities.Backward : Capabilities.Forward);
        IRegionExecutor[] executors =
        [
            new RegionRuntime([gpu, npu, mismatch, cpu]),
            new RegionPlanner([
                new(gpu, 4096, _ => throw new InvalidOperationException()),
                new(npu, 4096, _ => throw new InvalidOperationException()),
                new(mismatch, 4096, _ => throw new InvalidOperationException()),
                new(cpu, 4096, _ => new RegionCost(1, 0, 0, 0, 0, 0))])
        ];
        foreach (var executor in executors)
        {
            var result = executor.Execute(region, [BitConverter.GetBytes(4f)], new(null, true), default);
            Assert.Equal(Processor.Cpu, result.Target.Processor);
            Assert.Equal(-4f, BitConverter.ToSingle(Assert.Single(result.Tensors)));
            foreach (var required in new[] { Processor.Gpu, Processor.Npu })
                Assert.Throws<NotSupportedException>(() =>
                    executor.Execute(region, [BitConverter.GetBytes(4f)], new(required, true), default));
        }
    }

    [Fact]
    public void NativeBackendsAdvertiseOnlyQualifiedTrainingPhases()
    {
        var cpu = OrtRegionBackend.Cpu(1);
        var gpu = OrtRegionBackend.DirectML(0);
        Assert.Equal(Capabilities.Forward | Capabilities.Backward, cpu.Training);
        Assert.Equal(Capabilities.None, gpu.Training);
        Assert.True(TrainingPhasePolicy.AllowsRegion(gpu, RegionPhase.Inference));
        foreach (var phase in new[] { RegionPhase.Forward, RegionPhase.Backward })
        {
            Assert.True(TrainingPhasePolicy.AllowsRegion(cpu, phase));
            Assert.False(TrainingPhasePolicy.AllowsRegion(gpu, phase));
            var failure = Assert.Throws<RegionUnavailableException>(() =>
            {
                using var compiled = gpu.Compile(Program(phase), default);
            });
            Assert.Equal(RegionOutcome.UnsupportedPhase, failure.Reason);
        }
    }

    [Fact]
    public void CompiledProgramsDoNotCrossPhaseBoundaries()
    {
        using var session = new OrtRegionSession(OrtRegionBackend.Cpu(1), 3, 64 << 10);
        var runtime = new RegionRuntime([session]);
        foreach (var phase in new[] { RegionPhase.Inference, RegionPhase.Forward, RegionPhase.Backward, RegionPhase.Forward })
            runtime.Execute(Program(phase), [BitConverter.GetBytes(1f)], default, default);
        Assert.Equal(3, session.CachedPrograms);
        Assert.Equal(1, session.CacheHits);
        Assert.False(TrainingPhasePolicy.AllowsRegion(session, (RegionPhase)42));
    }

    [Fact]
    public void ReductionAndStatePublicationAreSeparateCapabilities()
    {
        Assert.True(TrainingPhasePolicy.Allows(Processor.Cpu, Capabilities.Reduction, Capabilities.Reduction));
        Assert.False(TrainingPhasePolicy.Allows(Processor.Cpu, Capabilities.Backward, Capabilities.Reduction));
        Assert.False(TrainingPhasePolicy.Allows(Processor.Cpu, Host, Host));
        Assert.False(TrainingPhasePolicy.Allows(Processor.Cpu, (Capabilities)255, Capabilities.WeightUpdate));
        foreach (var processor in new[] { Processor.Unverified, Processor.Gpu, Processor.Npu })
            Assert.Throws<NotSupportedException>(() => new TrainingStepTransaction<string>(1, processor, Host));
        foreach (var missing in new[] { Capabilities.Checkpoint, Capabilities.WeightUpdate, Capabilities.Reduction })
            Assert.Throws<NotSupportedException>(() => new TrainingStepTransaction<string>(1, Processor.Cpu, missing));
    }

    [Fact]
    public async Task DuplicateAcknowledgementOnlyReadsTheCommittedCheckpoint()
    {
        var run = new TrainingStepTransaction<string>(2, Processor.Cpu, Host);
        var stage = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        int updates = 0;
        Task<string> Start() => run.CommitAsync(1, First, _ =>
        {
            updates++;
            return stage.Task;
        }, default);
        var first = Start();
        await Assert.ThrowsAsync<InvalidOperationException>(Start);
        Assert.Equal(0, run.CommittedSteps);
        stage.SetResult("checkpoint 1");
        Assert.Equal("checkpoint 1", await first);
        Assert.Equal("checkpoint 1", await Start());
        Assert.Equal(1, updates);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            run.CommitAsync(1, Second, _ => Task.FromResult("conflict"), default));
        Assert.Equal("checkpoint 2", await run.CommitAsync(2, Second, _ => Task.FromResult("checkpoint 2"), default));
        await Assert.ThrowsAsync<InvalidOperationException>(Start);
        Assert.Equal(2, run.CommittedSteps);
        Assert.Equal(1, updates);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LossBeforeCommitLeavesOnlyTheLastValidatedSnapshot(bool cancel)
    {
        var run = new TrainingStepTransaction<string>(2, Processor.Cpu, Host);
        using var stop = new CancellationTokenSource();
        static Task<string> Unexpected(CancellationToken _) => throw new InvalidOperationException("Stage replayed.");
        await run.CommitAsync(1, First, _ => Task.FromResult("complete"), default);
        int updates = 0;
        Task<string> Next() => run.CommitAsync(2, Second, _ =>
        {
            updates++;
            if (!cancel) throw new IOException("Checkpoint interrupted.");
            stop.Cancel();
            return Task.FromResult("partial");
        }, stop.Token);
        if (cancel) await Assert.ThrowsAnyAsync<OperationCanceledException>(Next);
        else await Assert.ThrowsAsync<IOException>(Next);
        Assert.Equal("complete", await run.CommitAsync(1, First, Unexpected, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => run.CommitAsync(2, Second,
            _ => Task.FromResult("must not replay"), default));
        Assert.Equal(1, updates);
        Assert.Equal(1, run.CommittedSteps);
    }
}
