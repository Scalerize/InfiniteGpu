using System.Diagnostics;

namespace InfiniteGPU.Language.Numerics;

internal readonly record struct ProjectionTrial(bool Fused, KernelChoice? Choice = null, long Start = 0,
    ProjectionTiming? Timing = null)
{
    internal void End()
    {
        if (Timing != null) Timing.Observe(Start);
        else Choice?.End(Start);
    }
}

/// <summary>Profile one forward and all its frozen input derivatives, excluding the adapter graph.</summary>
internal sealed class ProjectionTiming(TrainingFusion group, int projections)
{
    private int _remaining = projections + 1;
    internal bool Ready => _remaining == 0;
    internal long Ticks { get; private set; }

    internal void Observe(long start)
    {
        Ticks += Stopwatch.GetTimestamp() - start;
        if (--_remaining == 0) group.Complete();
    }
}

/// <summary>Native autograd runs in reverse. Submit paired timings in the original call order.</summary>
internal sealed class TrainingFusion
{
    private readonly Queue<ProjectionTiming> _pending = [];
    internal KernelChoice Choice { get; } = new();

    internal ProjectionTrial Begin(int projections)
    {
        // At most one interleaved pair per outstanding graph. Short jobs should not pay
        // for instrumenting every layer before the first derivative has even arrived.
        if (Choice.Decided || _pending.Count >= Math.Min(2, Choice.Remaining))
            return new(Choice.Selected);
        bool fused = Choice.AlternativeAt(_pending.Count);
        var timing = new ProjectionTiming(this, fused ? 1 : projections);
        _pending.Enqueue(timing);
        return new(fused, null, Stopwatch.GetTimestamp(), timing);
    }

    internal void Complete()
    {
        while (_pending.TryPeek(out var next) && next.Ready)
            Choice.Register(_pending.Dequeue().Ticks);
    }

    internal void DiscardPending() => _pending.Clear();
}
