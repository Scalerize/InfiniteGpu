using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Features.Auth.Infrastructure;
using Microsoft.Extensions.Options;

namespace InfiniteGPU.Backend.Features.Availability.Infrastructure;

internal sealed class Readiness(IServiceScopeFactory scopes, IIngressReadiness ingress,
    TimeProvider clock, IOptions<AvailabilityOptions> options, IHostApplicationLifetime lifetime,
    ILogger<Readiness> logger)
{
    private readonly AvailabilityOptions _options = options.Value;
    private readonly Lock _gate = new();
    private Task<Result>? _pending;
    private sealed record Result(bool Ready, DateTimeOffset ValidUntil);

    public async Task<bool> IsReadyAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!ingress.IsVerified || lifetime.ApplicationStopping.IsCancellationRequested) return false;
        Task<Result> probe;
        lock (_gate)
        {
            // Callers share one bounded operation. A disconnected monitor must not cancel
            // the probe for other callers, or force more database traffic.
            if (_pending is null || _pending.IsCompleted &&
                (!_pending.IsCompletedSuccessfully || _pending.Result.ValidUntil <= clock.GetUtcNow()))
                _pending = ProbeAsync();
            probe = _pending;
        }
        var result = await probe.WaitAsync(ct);
        return result.Ready && ingress.IsVerified && !lifetime.ApplicationStopping.IsCancellationRequested;
    }

    private async Task<Result> ProbeAsync()
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping);
            timeout.CancelAfter(TimeSpan.FromSeconds(_options.TimeoutSeconds));
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await SchemaProbe.VerifyAsync(db, timeout.Token);
            return new(true, clock.GetUtcNow().AddSeconds(_options.HealthySeconds));
        }
        catch (Exception exception)
        {
            // Keep SQL error text, identifiers and connection parameters out of this public probe.
            if (!lifetime.ApplicationStopping.IsCancellationRequested)
                logger.LogWarning("Database readiness probe failed ({ErrorType})", exception.GetType().Name);
            return new(false, clock.GetUtcNow().AddSeconds(_options.UnhealthySeconds));
        }
    }
}
