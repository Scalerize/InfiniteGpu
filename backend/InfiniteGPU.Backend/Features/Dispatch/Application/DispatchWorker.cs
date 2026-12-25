using System.Diagnostics;
using InfiniteGPU.Backend.Features.Dispatch.Web;
using InfiniteGPU.Backend.Shared.Hubs;
using InfiniteGPU.Backend.Shared.Services;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;

namespace InfiniteGPU.Backend.Features.Dispatch.Application;

internal sealed partial class DispatchWorker(
    IServiceScopeFactory scopes, DispatchWakeup wakeup, TimeProvider clock, IOptions<DispatchOptions> options,
    IHubContext<TaskHub, ITaskHubClient> hub, IHostApplicationLifetime lifetime, ILogger<DispatchWorker> logger) : BackgroundService
{
    private static readonly ActivitySource ActivitySource = new("InfiniteGPU.Dispatch");
    private readonly DispatchOptions _limits = options.Value;

    [LoggerMessage(7111, LogLevel.Error, "Dispatch cycle ended with {ExceptionType}, durable leases will be recovered")]
    private static partial void DispatchCycleFailed(ILogger logger, string exceptionType);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!lifetime.ApplicationStarted.IsCancellationRequested)
        {
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = lifetime.ApplicationStarted.Register(() => ready.TrySetResult());
            await ready.Task.WaitAsync(stoppingToken);
        }
        var next = clock.GetUtcNow();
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
                    var recovered = await assignments.RecoverExpiredAsync(stoppingToken);
                    if (recovered.Count >= _limits.BatchSize) next = clock.GetUtcNow();
                    await Task.WhenAll(recovered.Select(item =>
                        DispatchEvents.FailedAsync(hub.Clients, item, item.Subtask.AssignedProviderId ?? "")))
                        .WaitAsync(interval, stoppingToken);
                }

                var devices = LiveWorkers.Next(_limits.CandidateWindow);
                if (devices.Length == 0) continue;
                var grants = await assignments.ReserveBatchAsync(devices, stoppingToken);
                if (grants.Count == 0) continue;
                if (grants.Count == _limits.BatchSize || LiveWorkers.Count > devices.Length) wakeup.Signal();
                await Task.WhenAll(grants.Select(grant => DispatchEvents.AssignedAsync(hub.Clients, grant)))
                    .WaitAsync(interval, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                DispatchCycleFailed(logger, ex.GetType().Name);
                next = clock.GetUtcNow() + interval;
                await Task.Delay(interval, clock, stoppingToken);
            }
        }
    }
}
