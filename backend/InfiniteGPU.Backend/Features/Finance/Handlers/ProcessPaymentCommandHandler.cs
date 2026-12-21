using InfiniteGPU.Backend.Data.Entities;
using InfiniteGPU.Backend.Features.Finance.Application;
using InfiniteGPU.Backend.Features.Finance.Commands;
using InfiniteGPU.Backend.Features.Finance.Domain;
using InfiniteGPU.Backend.Features.Finance.Infrastructure;
using Microsoft.Extensions.Options;
using Result = InfiniteGPU.Backend.Features.Finance.Application.FinanceResult<InfiniteGPU.Backend.Features.Finance.Commands.PaymentReceipt>;

namespace InfiniteGPU.Backend.Features.Finance.Handlers;

internal sealed class ProcessPaymentCommandHandler(
    FinanceStore store, IFinanceGateway gateway, IOptions<FinanceOptions> options)
{
    internal async Task<Result> StartAsync(ProcessPaymentCommand command, CancellationToken ct)
    {
        if (command.RequestId == Guid.Empty || !FinancePolicy.TryCents(command.Amount, out var cents))
            return Result.Invalid("Provide a request ID and a positive USD amount with at most two decimal places.");
        if (!gateway.Ready) return Result.Unavailable();
        if (await store.FindWalletAsync(command.UserId, ct) is null) return Result.Conflict("Account unavailable.");

        var payment = await store.PrepareCardAsync(command, ct);
        if (payment is null || payment.Amount != command.Amount) return Result.Conflict("This request ID is already in use.");
        if (payment.Status != PaymentStatus.Pending) return Existing(payment);
        if (string.IsNullOrEmpty(payment.IntentId) && payment.CreatedAt < store.Now.AddHours(-options.Value.ReplayHours))
            return new PaymentReceipt(payment.Id, "Closed");

        try
        {
            var intent = string.IsNullOrEmpty(payment.IntentId)
                ? await gateway.StartCardAsync(payment.Id, payment.UserId, cents, ct)
                : await gateway.ReadCardAsync(payment.IntentId, ct);
            if (!Matches(payment, intent) || !await store.BindCardAsync(payment, intent.Id, ct))
                return Result.Conflict("Payment details could not be verified.");
            return await FinishAsync(intent, true, ct);
        }
        catch (GatewayException e)
        {
            return e.DefinitelyDeclined ? Result.Invalid("Stripe declined this payment request.") : Result.Unavailable();
        }
    }

    internal async Task<Result> ConfirmAsync(ConfirmPaymentCommand command, CancellationToken ct)
    {
        if (!gateway.Ready) return Result.Unavailable();
        if (await store.FindWalletAsync(command.UserId, ct) is null) return Result.Conflict("Account unavailable.");
        var payment = await store.FindPaymentAsync(command.PaymentId, command.UserId, ct);
        if (payment is null || string.IsNullOrEmpty(payment.IntentId)) return Result.Conflict("Payment unavailable.");
        if (payment.Status != PaymentStatus.Pending) return Existing(payment);
        try
        {
            var intent = await gateway.ReadCardAsync(payment.IntentId, ct);
            if (!Matches(payment, intent)) return Result.Conflict("Payment details could not be verified.");
            return await FinishAsync(intent, false, ct);
        }
        catch (GatewayException) { return Result.Unavailable(); }
    }

    private async Task<Result> FinishAsync(CardIntent intent, bool exposeSecret, CancellationToken ct)
    {
        if (intent.Status == "succeeded")
        {
            var credited = await store.CreditCardAsync(intent, ct);
            return credited is null ? Result.Conflict("Payment confirmation is pending.") : Existing(credited);
        }
        if (intent.Status == "processing") return new PaymentReceipt(intent.OperationId, "Pending");
        if (intent.Status == "canceled") return new PaymentReceipt(intent.OperationId, "Closed");
        if (intent.Status is "requires_action" or "requires_confirmation" or "requires_payment_method" &&
            exposeSecret && !string.IsNullOrWhiteSpace(intent.ClientSecret))
            return new PaymentReceipt(intent.OperationId, "RequiresConfirmation", intent.ClientSecret);
        return Result.Conflict("Payment was not completed. Check your payment method.");
    }

    private static bool Matches(CardPayment payment, CardIntent intent) => payment.Id == intent.OperationId &&
        payment.UserId == intent.UserId && FinancePolicy.IsGatewayId(intent.Id, "pi_") &&
        (payment.IntentId.Length == 0 || payment.IntentId == intent.Id) &&
        payment.Amount == intent.Amount / 100m && intent.Currency == "usd";

    private static Result Existing(CardPayment payment) =>
        payment.Status == PaymentStatus.Paid
            ? new PaymentReceipt(payment.Id, "Paid")
            : new PaymentReceipt(payment.Id, "Closed");
}
