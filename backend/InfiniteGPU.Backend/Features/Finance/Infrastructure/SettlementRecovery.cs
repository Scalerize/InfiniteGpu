using InfiniteGPU.Backend.Features.Finance.Application;
using InfiniteGPU.Backend.Features.Finance.Handlers;
using Microsoft.Extensions.Options;

namespace InfiniteGPU.Backend.Features.Finance.Infrastructure;

internal sealed class SettlementRecovery(IServiceScopeFactory scopes, TimeProvider time,
    IFinanceGateway gateway, IOptions<FinanceOptions> options, ILogger<SettlementRecovery> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!gateway.Ready) return;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(options.Value.RecoveryIntervalSeconds), time);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var handler = scope.ServiceProvider.GetRequiredService<CreateSettlementCommandHandler>();
                var count = await handler.ResumeAsync(stoppingToken);
                if (count > 0) logger.LogInformation(new EventId(7213, "WithdrawalRecovery"),
                    "Checked {Count} pending withdrawals", count);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                logger.LogWarning(new EventId(7214, "WithdrawalRecoveryUnavailable"),
                    "Withdrawal recovery stopped with {ExceptionType}", ex.GetType().Name);
            }
        }
    }
}
