using System.Diagnostics;

namespace InfiniteGPU.Backend.Shared.Services;

/// <summary>Log a fixed operation name and a trace ID. Request values never enter the event payload.</summary>
internal sealed partial class RequestTelemetry
{
    private readonly ILogger _logger;
    private readonly string? _operation;
    private readonly long _started;
    internal string TraceId { get; }

    internal RequestTelemetry(ILogger logger, string? operation)
    {
        _started = Stopwatch.GetTimestamp();
        _logger = logger;
        _operation = operation;
        TraceId = (Activity.Current?.TraceId ?? ActivityTraceId.CreateRandom()).ToHexString();
        if (operation != null) Starting(logger, operation, TraceId);
    }

    internal static int Status(object? result, HttpResponse response)
    {
        // Typed Minimal API unions carry the HTTP status on the selected result.
        if (result is INestedHttpResult nested) result = nested.Result;
        return (result as IStatusCodeHttpResult)?.StatusCode ?? response.StatusCode;
    }

    internal void Complete(int? status)
    {
        if (_operation == null) return;
        var outcome = status switch { null => "Cancelled", >= 500 => "Failed", >= 400 => "Rejected", _ => "Succeeded" };
        Finished(_logger, _operation, TraceId, outcome, status, Stopwatch.GetElapsedTime(_started).TotalMilliseconds);
    }

    [LoggerMessage(4703, LogLevel.Information, "Starting {Operation} on trace {TraceId}")]
    private static partial void Starting(ILogger logger, string operation, string traceId);

    [LoggerMessage(4704, LogLevel.Information,
        "{Operation} on trace {TraceId} ended with {Outcome} ({StatusCode}) in {ElapsedMs} ms")]
    private static partial void Finished(ILogger logger, string operation, string traceId, string outcome,
        int? statusCode, double elapsedMs);
}
