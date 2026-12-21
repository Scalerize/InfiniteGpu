using Microsoft.Extensions.Options;

namespace InfiniteGPU.Backend.Features.Auth.Infrastructure;

internal sealed partial class AppServiceProbeWorker(AppServiceIngress ingress, IOptions<AppServiceIngressOptions> options,
    IHostApplicationLifetime lifetime, ILogger<AppServiceProbeWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // App Service must first finish warming the container. Never block startup or a request
        // on this self-check. No incoming request, even a failed challenge, initiates a probe.
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = lifetime.ApplicationStarted.Register(() => started.TrySetResult());
        await started.Task.WaitAsync(stoppingToken);
        int failures = 0;
        bool initial = true;
        while (!stoppingToken.IsCancellationRequested)
        {
            bool verified;
            try { verified = await ingress.VerifyAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception)
            {
                // Transport errors may contain private headers or remote configuration.
                verified = false;
            }
            if (verified)
            {
                if (initial || failures != 0) Verified(logger);
                failures = 0;
            }
            else
            {
                failures = Math.Min(11, failures + 1);
                if (failures is 1 or 5 or 10) Unavailable(logger, ingress.IsVerified);
            }
            initial = false;
            await Task.Delay(NextDelay(failures, options.Value.RefreshSeconds), stoppingToken);
        }
    }

    internal static TimeSpan NextDelay(int failures, int refreshSeconds) =>
        TimeSpan.FromSeconds(failures <= 0 ? refreshSeconds : Math.Min(refreshSeconds, 1 << Math.Min(failures - 1, 9)));

    [LoggerMessage(7330, LogLevel.Information, "App Service ingress verified for the current process")]
    private static partial void Verified(ILogger logger);

    [LoggerMessage(7331, LogLevel.Warning, "App Service ingress verification failed. Prior verification active: {Active}")]
    private static partial void Unavailable(ILogger logger, bool active);
}
