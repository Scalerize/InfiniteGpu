using System.Diagnostics;
using InfiniteGPU.Backend.Features.Dispatch.Web;
using InfiniteGPU.Backend.Shared.Hubs;
using InfiniteGPU.Backend.Shared.Services;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;

namespace InfiniteGPU.Backend.Features.Dispatch.Application;

internal interface IWaitingInference
{
    Task<(Guid Next, bool Changed)> RefitAsync(Guid after, CancellationToken ct);
}

internal sealed partial class DispatchWorker(
    IServiceScopeFactory scopes, DispatchWakeup wakeup, TimeProvider clock, IOptions<DispatchOptions> options,
    IHubContext<TaskHub, ITaskHubClient> hub, IHostApplicationLifetime lifetime, ILogger<DispatchWorker> logger) : BackgroundService
{
    private static readonly ActivitySource ActivitySource = new("InfiniteGPU.Dispatch");
    private readonly DispatchOptions _limits = options.Value;
    private readonly DispatchWakeup _refit = new();

    [LoggerMessage(7111, LogLevel.Error, "Dispatch cycle ended with {ExceptionType}, durable leases will be recovered")]
    private static partial void DispatchCycleFailed(ILogger logger, string exceptionType);

    [LoggerMessage(7112, LogLevel.Warning, "Pending inference could not be resized ({ExceptionType})")]
    private static partial void RefitFailed(ILogger logger, string exceptionType);

    // A cold metadata lookup must never occupy the SQL grant lock or delay other
    // reservations. Only one bounded probe may be outstanding on this instance.
    private async Task RefitAsync(CancellationToken ct)
    {
        Guid cursor = Guid.Empty;
        var spacing = TimeSpan.FromMilliseconds(_limits.RefitIntervalMilliseconds);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                // While a pass is in progress, leave any new hint in the channel.
                // Arrivals sorting before the cursor then get a fresh pass even if
                // the fleet changed while the last SQL query was running.
                if (cursor == Guid.Empty) await _refit.WaitAsync(Timeout.InfiniteTimeSpan, ct);
                if (!LiveWorkers.CanRefit)
                {
                    cursor = Guid.Empty;
                    continue;
                }
                await using (var scope = scopes.CreateAsyncScope())
                {
                    if (scope.ServiceProvider.GetService<IWaitingInference>() is not { } queue) return;
                    var result = await queue.RefitAsync(cursor, ct);
                    cursor = result.Next;
                    if (result.Changed) wakeup.Signal();
                }
                await Task.Delay(spacing, clock, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                cursor = Guid.Empty;
                RefitFailed(logger, ex.GetType().Name);
            }
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!lifetime.ApplicationStarted.IsCancellationRequested)
        {
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = lifetime.ApplicationStarted.Register(() => ready.TrySetResult());
            await ready.Task.WaitAsync(stoppingToken);
        }
        var next = clock.GetUtcNow();
        var probe = RefitAsync(stoppingToken);
        var interval = TimeSpan.FromSeconds(_limits.SweepSeconds);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var delay = next - clock.GetUtcNow();
                if (delay > TimeSpan.Zero) await wakeup.WaitAsync(delay, stoppingToken);

                using var activity = ActivitySource.StartActivity("Dispatch", ActivityKind.Internal);
                await using var scope = scopes.CreateAsyncScope();
                var assignments = scope.ServiceProvider.GetRequiredService<TaskAssignmentService>();
                if (clock.GetUtcNow() >= next)
                {
                    next = clock.GetUtcNow() + interval;
                    if (scope.ServiceProvider.GetService<Infrastructure.WorkerRegistry>() is { } registry &&
                        await registry.DisconnectDisabledPhonesAsync(stoppingToken) >= _limits.BatchSize)
                        next = clock.GetUtcNow();
                    var recovered = await assignments.RecoverExpiredAsync(stoppingToken);
                    if (recovered.Count >= _limits.BatchSize) next = clock.GetUtcNow();
                    if (scope.ServiceProvider.GetService<Infrastructure.DispatchStore>() is { } store &&
                        await store.ExpireRegionsAsync(stoppingToken) >= _limits.BatchSize)
                        next = clock.GetUtcNow();
                    await Task.WhenAll(recovered.Select(item =>
                        DispatchEvents.FailedAsync(hub.Clients, item, item.Subtask.AssignedProviderId ?? "")))
                        .WaitAsync(interval, stoppingToken);
                }

                var grants = await assignments.ReserveConnectedAsync(stoppingToken);
                if (grants.Count < _limits.BatchSize && LiveWorkers.CanRefit) _refit.Signal();
                if (grants.Count == 0) continue;
                if (grants.Count == _limits.BatchSize || LiveWorkers.Count > _limits.CandidateWindow ||
                    grants.Any(g => g.Subtask.AssignedProviderId == g.Subtask.Task.UserId)) wakeup.Signal();
                await Task.WhenAll(grants.Select(grant => DispatchEvents.AssignedAsync(hub.Clients, grant)))
                    .WaitAsync(interval, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                DispatchCycleFailed(logger, ex.GetType().Name);
                next = clock.GetUtcNow() + interval;
                try { await Task.Delay(interval, clock, stoppingToken); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            }
        }
        await probe;
    }
}
