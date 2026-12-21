using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using InfiniteGPU.Backend.Features.Finance.Application;
using Microsoft.Extensions.Options;
using Stripe;

namespace InfiniteGPU.Backend.Features.Finance.Infrastructure;

/// <summary>All outbound Stripe calls pass through a bounded, redacted boundary. No process-global API key.</summary>
internal sealed partial class StripeGateway : IFinanceGateway
{
    private readonly StripeClient? _client;
    private readonly TimeSpan _timeout;
    private readonly ILogger<StripeGateway> _logger;

    public StripeGateway(IOptions<StripeKeys> keys, IOptions<FinanceOptions> options, ILogger<StripeGateway> logger)
    {
        if (keys.Value.Configured) _client = new StripeClient(keys.Value.SecretKey!);
        _timeout = TimeSpan.FromSeconds(options.Value.GatewayTimeoutSeconds);
        _logger = logger;
    }

    public bool Ready => _client is not null;

    public Task<CardIntent> StartCardAsync(Guid id, string userId, long cents, CancellationToken ct) =>
        CallAsync("CreatePaymentIntent", async (client, token) =>
        {
            var intent = await new PaymentIntentService(client).CreateAsync(new PaymentIntentCreateOptions
            {
                Amount = cents, Currency = "usd", PaymentMethodTypes = ["card"],
                Metadata = new() { ["payment_id"] = id.ToString("D"), ["user_id"] = userId, ["type"] = "balance_topup" }
            }, Key("card", id), token);
            return Card(intent);
        }, ct);

    public Task<CardIntent> ReadCardAsync(string stripeId, CancellationToken ct) =>
        CallAsync("RetrievePaymentIntent", async (client, token) =>
            Card(await new PaymentIntentService(client).GetAsync(stripeId, cancellationToken: token)), ct);

    private static CardIntent Card(PaymentIntent intent)
    {
        if (intent.Metadata is null || intent.Metadata.GetValueOrDefault("type") != "balance_topup" ||
            !Guid.TryParse(intent.Metadata.GetValueOrDefault("payment_id"), out var id)) throw new GatewayException();
        return new CardIntent(intent.Id, id, intent.Metadata.GetValueOrDefault("user_id") ?? string.Empty,
            intent.Amount, intent.AmountReceived, intent.Currency, intent.Status, intent.ClientSecret);
    }

    public Task<ConnectedAccount> OpenAccountAsync(string userId, string country, string? email, CancellationToken ct) =>
        CallAsync("CreateConnectedAccount", async (client, token) =>
        {
            var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(userId)));
            var account = await new AccountService(client).CreateAsync(new AccountCreateOptions
            {
                Type = "express", Email = email, Country = country,
                Capabilities = new AccountCapabilitiesOptions
                {
                    Transfers = new AccountCapabilitiesTransfersOptions { Requested = true }
                }
            }, new RequestOptions { IdempotencyKey = $"infinite-account-{key}" }, token);
            return Destination(account);
        }, ct);

    public Task<ConnectedAccount> ReadAccountAsync(string id, CancellationToken ct) =>
        CallAsync("RetrieveConnectedAccount", async (client, token) =>
            Destination(await new AccountService(client).GetAsync(id, cancellationToken: token)), ct);

    private static ConnectedAccount Destination(Account account)
    {
        var cadence = account.Settings?.Payouts?.Schedule?.Interval;
        return new ConnectedAccount(account.Id, account.PayoutsEnabled && account.Capabilities?.Transfers == "active" &&
            cadence is "daily" or "weekly" or "monthly" or "manual", cadence == "manual", account.DefaultCurrency);
    }

    public Task<string> OnboardingAsync(string accountId, Uri returnUri, CancellationToken ct) =>
        CallAsync("CreateAccountLink", async (client, token) =>
        {
            var link = await new AccountLinkService(client).CreateAsync(new AccountLinkCreateOptions
            {
                Account = accountId, Type = "account_onboarding",
                RefreshUrl = new Uri(returnUri, "?connect=refresh").AbsoluteUri,
                ReturnUrl = new Uri(returnUri, "?connect=return").AbsoluteUri
            }, cancellationToken: token);
            return link.Url;
        }, ct);

    public Task<Funding> TransferAsync(Guid id, string accountId, long cents, bool manual, CancellationToken ct) =>
        CallAsync("CreateTransfer", async (client, token) =>
        {
            var transfer = await new TransferService(client).CreateAsync(new TransferCreateOptions
            {
                Amount = cents, Currency = "usd", Destination = accountId,
                Metadata = new()
                {
                    ["settlement_id"] = id.ToString("D"), ["type"] = "provider_settlement",
                    ["manual"] = manual ? "true" : "false"
                }
            }, Key("transfer", id), token);
            return new Funding(transfer.Id, id, transfer.DestinationId, transfer.Amount,
                transfer.Currency, manual, transfer.AmountReversed);
        }, ct);

    public async Task<BankPayout?> PayoutAsync(Guid id, string transferId, string accountId, long cents,
        CancellationToken ct)
    {
        var balance = await CallAsync("RetrieveConnectedBalance", (client, token) =>
            new BalanceService(client).GetAsync(requestOptions: new RequestOptions { StripeAccount = accountId },
                cancellationToken: token), ct);
        if (!balance.Available.Any(item => item.Currency == "usd" && item.Amount >= cents)) return null;

        return await CallAsync("CreateManualPayout", async (client, token) =>
        {
            var options = Key("payout", id);
            options.StripeAccount = accountId;
            var payout = await new PayoutService(client).CreateAsync(new PayoutCreateOptions
            {
                Amount = cents, Currency = "usd",
                Metadata = new() { ["settlement_id"] = id.ToString("D"), ["transfer_id"] = transferId }
            }, options, token);
            return new BankPayout(payout.Id, accountId, payout.Amount, payout.Currency, payout.Status, id, transferId);
        }, ct);
    }

    private static RequestOptions Key(string operation, Guid id) =>
        new() { IdempotencyKey = $"infinite-{operation}-{id:N}" };

    private async Task<T> CallAsync<T>(string operation, Func<StripeClient, CancellationToken, Task<T>> run, CancellationToken ct)
    {
        if (_client is null) throw new GatewayException();
        var started = Stopwatch.GetTimestamp();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(_timeout);
        var outcome = "Succeeded";
        try { return await run(_client, timeout.Token); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            outcome = "Cancelled";
            throw;
        }
        catch (OperationCanceledException)
        {
            outcome = "Timeout";
            throw new GatewayException();
        }
        catch (StripeException error)
        {
            var definitive = error.HttpStatusCode is HttpStatusCode.BadRequest or HttpStatusCode.PaymentRequired &&
                error.StripeError?.Type is "invalid_request_error" or "card_error";
            outcome = definitive ? "Declined" : "Unconfirmed";
            throw new GatewayException(definitive);
        }
        catch (Exception)
        {
            outcome = "Unconfirmed";
            throw new GatewayException();
        }
        finally
        {
            StripeCall(_logger, operation, outcome, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
    }

    [LoggerMessage(7200, LogLevel.Information, "Stripe {Operation} ended with {Outcome} in {ElapsedMs} ms")]
    private static partial void StripeCall(ILogger logger, string operation, string outcome, double elapsedMs);
}
