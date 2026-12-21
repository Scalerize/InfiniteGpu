using System.Diagnostics;
using InfiniteGPU.Backend.Data.Entities;
using InfiniteGPU.Backend.Features.Finance.Application;
using InfiniteGPU.Backend.Features.Finance.Commands;
using InfiniteGPU.Backend.Features.Finance.Domain;
using InfiniteGPU.Backend.Features.Finance.Infrastructure;
using Microsoft.Extensions.Options;
using Result = InfiniteGPU.Backend.Features.Finance.Application.FinanceResult<InfiniteGPU.Backend.Features.Finance.Commands.SettlementReceipt>;
using Setup = InfiniteGPU.Backend.Features.Finance.Application.FinanceResult<InfiniteGPU.Backend.Features.Finance.Commands.PayoutSetup>;

namespace InfiniteGPU.Backend.Features.Finance.Handlers;

internal sealed partial class CreateSettlementCommandHandler(
    FinanceStore store, IFinanceGateway gateway, IOptions<FinanceOptions> options, IOptions<StripeKeys> keys,
    ILogger<CreateSettlementCommandHandler> logger)
{
    private readonly FinanceOptions _limits = options.Value;

    internal async Task<Setup> SetupAsync(SetupPayoutCommand command, CancellationToken ct)
    {
        if (!gateway.Ready || !Uri.TryCreate(_limits.FrontendUrl, UriKind.Absolute, out var frontend) ||
            keys.Value.Live && (frontend.Scheme != "https" || frontend.IsLoopback))
            return Setup.Unavailable();
        var wallet = await store.FindWalletAsync(command.UserId, ct);
        if (wallet is null) return Setup.Conflict("Account unavailable.");

        try
        {
            ConnectedAccount account;
            if (string.IsNullOrEmpty(wallet.ConnectedAccountId))
            {
                var country = command.Country?.Trim().ToUpperInvariant();
                if (!FinancePolicy.IsCountry(country)) return Setup.Invalid("Select your country of residence.");
                account = await gateway.OpenAccountAsync(wallet.UserId, country!, wallet.Email, ct);
                if (!FinancePolicy.IsGatewayId(account.Id, "acct_", 128) ||
                    !await store.LinkAccountAsync(wallet.UserId, account.Id, country!, ct))
                    return Setup.Conflict("Could not link the Stripe account.");
            }
            else
            {
                account = await gateway.ReadAccountAsync(wallet.ConnectedAccountId, ct);
                if (account.Id != wallet.ConnectedAccountId) return Setup.Conflict("Payment account mismatch.");
            }
            if (account.PaymentsReady) return new PayoutSetup(true, null);
            var onboarding = await gateway.OnboardingAsync(account.Id, new Uri(frontend, "/stripe-connect.html"), ct);
            if (!FinancePolicy.IsOnboardingUrl(onboarding)) return Setup.Unavailable();
            return new PayoutSetup(false, onboarding);
        }
        catch (GatewayException e)
        {
            return e.DefinitelyDeclined ? Setup.Invalid("Stripe cannot open this account. Check your country and eligibility.")
                : Setup.Unavailable();
        }
    }

    internal async Task<Result> Handle(CreateSettlementCommand command, CancellationToken ct)
    {
        if (command.RequestId == Guid.Empty || !FinancePolicy.TryCents(command.Amount, out _) ||
            command.Amount < _limits.MinimumSettlementUsd)
            return Result.Invalid($"Enter at least ${_limits.MinimumSettlementUsd} with at most two decimal places.");
        if (!gateway.Ready) return Result.Unavailable();
        var wallet = await store.FindWalletAsync(command.UserId, ct);
        if (wallet is null) return Result.Conflict("Account unavailable.");
        var existing = await store.FindOutgoingAsync(command.RequestId, command.UserId, ct);
        if (existing is not null)
            return existing.Amount == command.Amount && existing.Reserved.HasValue
                ? Describe(existing) : Result.Conflict("This request ID is already in use.");
        if (FinancePolicy.Withdrawable(wallet.Balance, wallet.Earnings, wallet.Committed) < command.Amount)
            return Result.Invalid("This amount exceeds your available compute earnings.");
        if (string.IsNullOrEmpty(wallet.ConnectedAccountId)) return new SettlementReceipt(command.RequestId, "NeedsSetup");

        ConnectedAccount account;
        try { account = await gateway.ReadAccountAsync(wallet.ConnectedAccountId, ct); }
        catch (GatewayException) { return Result.Unavailable(); }
        if (account.Id != wallet.ConnectedAccountId) return Result.Conflict("Payment account mismatch.");
        if (!account.PaymentsReady) return new SettlementReceipt(command.RequestId, "NeedsSetup");
        if (account.Manual && !keys.Value.ConnectConfigured) return Result.Unavailable();
        if (account.Manual && account.Currency != "usd")
            return Result.Invalid("Manual withdrawals require a USD payout account. Contact support before withdrawing.");

        var reserved = await store.ReserveAsync(command, account.Id, ct);
        if (reserved is null) return Result.Conflict("Your available earnings changed. Refresh and check your balance.");
        if (reserved.Status != SettlementStatus.Pending || reserved.TransferId is not null || reserved.Updated.HasValue)
            return Describe(reserved);
        return Describe(await ProcessAsync(reserved, account, ct));
    }

    internal async Task<int> ResumeAsync(CancellationToken ct)
    {
        var now = store.Now;
        var pending = await store.RetryableAsync(now.AddHours(-_limits.ReplayHours),
            now.AddSeconds(-_limits.RecoveryIntervalSeconds), _limits.RecoveryBatchSize, ct);
        foreach (var item in pending)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var account = await gateway.ReadAccountAsync(item.AccountId!, ct);
                if (account.Id == item.AccountId && account.PaymentsReady &&
                    (!account.Manual || account.Currency == "usd" && keys.Value.ConnectConfigured))
                    await ProcessAsync(item, account, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(new EventId(7210, "WithdrawalRetryFailed"),
                    "Recovery of withdrawal {OperationId} stopped with {ExceptionType}", item.Id, ex.GetType().Name);
            }
        }
        return pending.Count;
    }

    private async Task<Outgoing> ProcessAsync(Outgoing item, ConnectedAccount account, CancellationToken ct)
    {
        if (item.Released.HasValue || item.NeedsReview || !item.Reserved.HasValue ||
            item.Reserved.Value < store.Now.AddHours(-_limits.ReplayHours) ||
            !FinancePolicy.TryCents(item.Amount, out var cents)) return item;
        if (await store.RecordAttemptAsync(item, store.Now, ct) != 1)
            return await store.FindOutgoingAsync(item.Id, item.UserId, ct) ?? item;
        var started = Stopwatch.GetTimestamp();
        Started(logger, item.Id);
        try
        {
            if (item.TransferId is null && item.Status == SettlementStatus.Pending)
            {
                Funding transfer;
                try { transfer = await gateway.TransferAsync(item.Id, account.Id, cents, account.Manual, ct); }
                // A later rejection cannot rule out an earlier transfer whose response was lost.
                catch (GatewayException declined) when (declined.DefinitelyDeclined && !item.Updated.HasValue)
                {
                    item = await store.ReleaseAsync(item.Id, account.Id, item.Amount, null, ct) ?? item;
                    return item;
                }
                if (transfer.OperationId != item.Id || transfer.AccountId != account.Id || transfer.Amount != cents ||
                    transfer.Manual != account.Manual || transfer.Currency != "usd") return item;
                item = await store.ApplyTransferAsync(transfer, ct) ?? item;
            }

            // An automatic payout schedule belongs to the connected account. Issuing another payout
            // would risk paying twice. Only legacy manual USD accounts use this path.
            if (item is { Status: SettlementStatus.Processing, TransferId: not null, PayoutId: null, NeedsReview: false }
                && account.Manual && account.Currency == "usd")
            {
                var payout = await gateway.PayoutAsync(item.Id, item.TransferId, account.Id, cents, ct);
                if (payout is not null && payout.OperationId == item.Id && payout.Amount == cents &&
                    payout.AccountId == account.Id && payout.TransferId == item.TransferId)
                    item = await store.ApplyPayoutAsync(payout, ct) ?? item;
            }
            return item;
        }
        catch (GatewayException)
        {
            // Keep the reservation. Retry with the identical operation key during the provider's retention window.
            return item;
        }
        finally
        {
            Ended(logger, item.Id, item.Status, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
    }

    private SettlementReceipt Describe(Outgoing item)
    {
        var overdue = item.Reserved < store.Now.AddHours(-_limits.ReplayHours) && item.PayoutId is null &&
            item.Status is SettlementStatus.Pending or SettlementStatus.Processing;
        return new SettlementReceipt(item.Id,
            item.NeedsReview && item.Status != SettlementStatus.Failed || overdue ? "Review" : item.Status.ToString());
    }

    [LoggerMessage(7211, LogLevel.Information, "Submitting reserved withdrawal {OperationId}")]
    private static partial void Started(ILogger logger, Guid operationId);

    [LoggerMessage(7212, LogLevel.Information, "Withdrawal {OperationId} ended as {Status} after {ElapsedMs} ms")]
    private static partial void Ended(ILogger logger, Guid operationId, SettlementStatus status, double elapsedMs);
}
