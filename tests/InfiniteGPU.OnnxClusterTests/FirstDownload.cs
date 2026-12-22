using System.Diagnostics;
using Microsoft.AspNetCore.Http;

namespace InfiniteGPU.OnnxClusterTests;

/// <summary>Keep the compiler's first model download in flight while the requester inspects the hold.</summary>
internal sealed class FirstDownload
{
    private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TimeSpan Held { get; private set; }

    internal async Task HoldAsync(HttpContext context, RequestDelegate next)
    {
        if (context.Request.Path == "/api/tasks/artifact" && HttpMethods.IsGet(context.Request.Method) &&
            _started.TrySetResult())
        {
            long start = Stopwatch.GetTimestamp();
            await _resume.Task.WaitAsync(TimeSpan.FromSeconds(25), context.RequestAborted);
            Held = Stopwatch.GetElapsedTime(start);
        }
        await next(context);
    }

    internal Task WaitAsync(CancellationToken ct) => _started.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
    internal void Resume() => _resume.TrySetResult();
}
