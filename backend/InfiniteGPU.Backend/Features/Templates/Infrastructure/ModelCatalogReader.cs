using InfiniteGPU.Backend.Features.Language.Infrastructure;
using InfiniteGPU.Backend.Features.Templates.Application;
using InfiniteGPU.Compute.Hub;
using System.Diagnostics;

namespace InfiniteGPU.Backend.Features.Templates.Infrastructure;

internal sealed partial class ModelCatalogReader(HubClient hub, ModelCatalog native, PipelineMetadataCache cache,
    ILogger<ModelCatalogReader> log) : IModelCatalogReader
{
    [LoggerMessage(4705, LogLevel.Information,
        "Hugging Face metadata lookup {Outcome} on trace {TraceId} after {ElapsedMs} ms with HTTP {StatusCode}")]
    private static partial void Lookup(ILogger logger, string outcome, string? traceId, double elapsedMs, int? statusCode);

    public async Task<PipelineBundle> ReadAsync(string model, string? revision, CancellationToken ct)
    {
        if (cache.TryGet(model, revision, out var bundle)) return bundle;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(cache.Timeout);
        var gate = cache.Gate(model, revision);
        await gate.WaitAsync(timeout.Token);
        try
        {
            if (cache.TryGet(model, revision, out bundle)) return bundle;
            var start = Stopwatch.GetTimestamp();
            string outcome = "Rejected";
            int? status = null;
            try
            {
                bundle = await hub.InspectAsync(model, revision, timeout.Token);
                cache.Remember(model, revision, bundle);
                outcome = "Succeeded";
                status = StatusCodes.Status200OK;
                return bundle;
            }
            catch (OperationCanceledException)
            {
                outcome = ct.IsCancellationRequested ? "Cancelled" : "TimedOut";
                throw;
            }
            catch (HttpRequestException ex)
            {
                status = (int?)ex.StatusCode;
                outcome = "Unavailable";
                throw;
            }
            finally
            {
                Lookup(log, outcome, Activity.Current?.TraceId.ToString(), Stopwatch.GetElapsedTime(start).TotalMilliseconds, status);
            }
        }
        finally { gate.Release(); }
    }

    public async Task<bool> SupportsNativeAsync(PipelineBundle bundle, CancellationToken ct)
    {
        try
        {
            await native.ResolveAsync(bundle.Repository, bundle.Revision, ct);
            return true;
        }
        catch (Exception e) when (e is NotSupportedException or InvalidDataException or ArgumentException)
        {
            return false;
        }
    }
}
