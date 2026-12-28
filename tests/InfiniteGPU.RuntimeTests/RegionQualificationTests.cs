using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Xunit;

namespace InfiniteGPU.RuntimeTests;

public sealed class RegionQualificationTests
{
    [Fact]
    public void ShortIdleWindowsContinueThePreviousPairAndKeepTheGrantedBackends()
    {
        var cpu = OrtRegionBackend.Cpu(1);
        var revoked = OrtRegionBackend.DirectML(0);
        var sequence = new RegionCalibration.Qualification(
            [new(cpu, 8 << 20), new(revoked, 8 << 20)], new(null, false), training: true);
        var shortBudget = TimeSpan.FromTicks(1);
        var partial = sequence.Advance(shortBudget, TimeSpan.FromSeconds(30), default);
        Assert.True(sequence.Pending);
        Assert.Null(partial.Inference);
        Assert.NotNull(partial.Training);
        Assert.Empty(partial.Training.Timings.Forward!.Gpu);
        Assert.Empty(partial.Training.For(cpu).Backward!.Gpu);
        Assert.Throws<InvalidOperationException>(() => revoked.WithTraining(partial.Training));
        Assert.Throws<OperationCanceledException>(() => sequence.Advance(shortBudget, shortBudget, new(true)));

        // No warm-up on the same pair on the next idle refresh. The second sample
        // completes the first family and later refreshes must not disturb that timing.
        var next = sequence.Advance(shortBudget, shortBudget, default);
        var first = Assert.Single(Assert.IsType<InfiniteGPU.Contracts.Models.OnnxTimingsDto>(next.Inference).Cpu);
        Assert.Equal("MatMul", first.Operation);
        next.Inference!.Cpu[0] = default;
        for (int i = 0; i < 8 && sequence.Pending; i++)
            sequence.Advance(shortBudget, shortBudget, default);
        Assert.False(sequence.Pending);
        var finished = sequence.Advance(shortBudget, shortBudget, default);
        Assert.True(finished.Inference!.Valid);
        Assert.Equal(5, finished.Inference.Cpu.Length);
        Assert.Equal(first, finished.Inference.Cpu[0]);
        Assert.Empty(finished.Inference.Gpu);
        Assert.Empty(finished.Inference.Npu);
        Assert.Equal(partial.Training.Timings.Forward!.Cpu, finished.Training!.Timings.Forward!.Cpu);
    }

    [Fact]
    public void InvalidBudgetsNeverStartProbesAndARejectedSampleIsNotRetriedForever()
    {
        var sequence = new RegionCalibration.Qualification(
            [new(OrtRegionBackend.Cpu(1), 16)], default, training: true);
        var window = TimeSpan.FromSeconds(3);
        Assert.Throws<ArgumentOutOfRangeException>(() => sequence.Advance(default, window, default));
        Assert.Throws<ArgumentOutOfRangeException>(() => sequence.Advance(window, default, default));
        var sample = sequence.Advance(window, window, default);
        Assert.Null(sample.Training);
        Assert.False(sequence.Pending);
        Assert.All(sample.Inference!.Cpu, point =>
        {
            Assert.Equal(0, point.SmallRun);
            Assert.Equal(0, point.LargeRun);
        });
    }
}
