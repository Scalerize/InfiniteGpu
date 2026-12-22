using System.Diagnostics;
using InfiniteGPU.Backend.Shared.Hubs;
using Microsoft.AspNetCore.SignalR;

namespace InfiniteGPU.OnnxClusterTests;

/// <summary>Track only method timings and error counts. Never retain arguments, results or connection metadata.</summary>
internal sealed class LeaseTimings : IHubFilter
{
    private readonly Lock _sync = new();
    private int _progress, _submissions, _errors;
    private TimeSpan _maxProgress, _maxSubmission;

    public async ValueTask<object?> InvokeMethodAsync(HubInvocationContext call,
        Func<HubInvocationContext, ValueTask<object?>> next)
    {
        bool progress = call.HubMethodName == nameof(TaskHub.ReportLeaseProgress);
        if (!progress && call.HubMethodName != nameof(TaskHub.SubmitResult)) return await next(call);
        long started = Stopwatch.GetTimestamp();
        try { return await next(call); }
        catch
        {
            Interlocked.Increment(ref _errors);
            throw;
        }
        finally
        {
            var elapsed = Stopwatch.GetElapsedTime(started);
            lock (_sync)
            {
                if (progress)
                {
                    _progress++;
                    if (elapsed > _maxProgress) _maxProgress = elapsed;
                }
                else
                {
                    _submissions++;
                    if (elapsed > _maxSubmission) _maxSubmission = elapsed;
                }
            }
        }
    }

    internal void Report()
    {
        lock (_sync)
            Console.WriteLine($"SignalR server durations: {_progress} progress calls (max {_maxProgress.TotalMilliseconds:F0} ms), " +
                $"{_submissions} submissions (max {_maxSubmission.TotalMilliseconds:F0} ms), {_errors} errors.");
    }
}
