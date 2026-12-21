using Microsoft.Extensions.Options;

namespace InfiniteGPU.Backend.Features.Auth.Infrastructure;

internal sealed partial class ResetDeliveryWorker(IServiceScopeFactory scopes, AuthAdmission admission,
    IOptions<AuthOptions> options, ILogger<ResetDeliveryWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var address in admission.PendingAsync(stoppingToken))
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(options.Value.ResetDeliveryTimeoutSeconds));
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<ResetDelivery>().DeliverAsync(address, timeout.Token);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                // Transport exceptions can include a URL, message body or address. Log only the type.
                Failed(logger, ex.GetType().Name);
            }
        }
    }

    [LoggerMessage(7320, LogLevel.Warning, "Password reset delivery failed with {ExceptionType}")]
    private static partial void Failed(ILogger logger, string exceptionType);
}
