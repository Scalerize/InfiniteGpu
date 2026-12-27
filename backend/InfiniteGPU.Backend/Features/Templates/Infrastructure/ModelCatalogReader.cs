using InfiniteGPU.Backend.Features.Language.Infrastructure;
using InfiniteGPU.Backend.Features.Templates.Application;
using InfiniteGPU.Compute.Hub;
using System.Diagnostics;

namespace InfiniteGPU.Backend.Features.Templates.Infrastructure;

internal sealed partial class ModelCatalogReader(ModelCatalog native, PipelineMetadataCache cache,
    ILogger<ModelCatalogReader> log) : IModelCatalogReader
{
    [LoggerMessage(4705, LogLevel.Information,
        "Hugging Face metadata lookup {Outcome} on trace {TraceId} after {ElapsedMs} ms with HTTP {StatusCode}")]
    private static partial void Lookup(ILogger logger, string outcome, string? traceId, double elapsedMs, int? statusCode);

    public Task<PipelineBundle> ReadAsync(string model, string? revision, CancellationToken ct) =>
        ReadSelectedAsync(model, revision, null, ct);

    public Task<PipelineAdapter> PinAdapterAsync(PipelineAdapter adapter, CancellationToken ct) =>
        native.PinAdapterAsync(adapter, ct);

    public async Task<PipelineBundle> ReadSelectedAsync(string model, string? revision,
        IReadOnlyDictionary<string, string>? pins, CancellationToken ct, PipelineAdapter? adapter = null)
    {
        var identity = ComponentSelection.Key(pins, adapter);
        if (cache.TryGet(model, revision, out var bundle, identity)) return bundle;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(cache.Timeout);
        var gate = cache.Gate(model, revision);
        await gate.WaitAsync(timeout.Token);
        try
        {
            if (cache.TryGet(model, revision, out bundle, identity)) return bundle;
            var start = Stopwatch.GetTimestamp();
            string outcome = "Rejected";
            int? status = null;
            try
            {
                bundle = await native.InspectAsync(model, revision, timeout.Token, pins, adapter);
                cache.Remember(model, revision, bundle, identity);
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
}
