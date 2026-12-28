using System;
using System.Diagnostics;
using System.Threading;

namespace InfiniteGPU.Desktop.Services;

/// <summary>Keep the timer that interrupts blocked pipes and check the monotonic clock at handoffs.
/// Timer callbacks can run late when the process has few available threads.</summary>
internal readonly struct WorkerDeadline
{
    private readonly CancellationTokenSource _source;
    private readonly TimeSpan _limit;
    private readonly long _started;

    internal WorkerDeadline(CancellationTokenSource source, TimeSpan limit)
    {
        _source = source;
        _limit = limit;
        _started = Stopwatch.GetTimestamp();
        source.CancelAfter(limit);
    }

    internal void Check()
    {
        if (_limit != Timeout.InfiniteTimeSpan && Stopwatch.GetElapsedTime(_started) >= _limit)
            _source.Cancel();
        _source.Token.ThrowIfCancellationRequested();
    }
}
