using InfiniteGPU.Backend.Data.Entities;
using InfiniteGPU.Backend.Features.Finance.Application;
using InfiniteGPU.Backend.Features.Finance.Commands;
using InfiniteGPU.Backend.Features.Finance.Domain;
using Microsoft.EntityFrameworkCore;
using Task = System.Threading.Tasks.Task;

namespace InfiniteGPU.Backend.Features.Finance.Infrastructure;

internal sealed partial class FinanceStore
{
    internal Task<CardPayment?> FindPaymentAsync(Guid id, string user, CancellationToken ct) =>
        FinanceQueries.PaymentByOwner(db, id, user, ct);

    internal async Task<CardPayment?> PrepareCardAsync(ProcessPaymentCommand command, CancellationToken ct)
    {
        var result = await AtomicAsync<CardPayment>(async token =>
        {
            var existing = await FindPaymentAsync(command.RequestId, command.UserId, token);
            if (existing is not null) return existing;
            var now = Now;
            db.Payments.Add(new Payment
            {
                Id = command.RequestId, UserId = command.UserId, Amount = command.Amount, Status = PaymentStatus.Pending,
                CreatedAtUtc = now, StripeId = ""
            });
            return new CardPayment(command.RequestId, command.UserId, command.Amount, 0, "", PaymentStatus.Pending, now);
        }, ct);
        return result ?? await FindPaymentAsync(command.RequestId, command.UserId, ct);
    }

    internal async Task<bool> BindCardAsync(CardPayment payment, string intentId, CancellationToken ct)
    {
        var now = Now;
        var changed = await db.Payments.Where(p => p.Id == payment.Id && p.UserId == payment.UserId &&
                p.Status == PaymentStatus.Pending && p.Amount == payment.Amount &&
                (p.StripeId == "" || p.StripeId == intentId))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(p => p.StripeId, intentId).SetProperty(p => p.UpdatedAtUtc, now), ct);
        return changed == 1 || (await FindPaymentAsync(payment.Id, payment.UserId, ct))?.IntentId == intentId;
    }

    private static bool IsCaptured(CardIntent intent) => intent.Status == "succeeded" && intent.Currency == "usd" &&
        FinancePolicy.IsGatewayId(intent.Id, "pi_") && intent.Amount > 0 && intent.Received == intent.Amount;

    internal async Task<bool> HistoricalCardSettledAsync(CardIntent intent, CancellationToken ct)
    {
        if (!IsCaptured(intent) || intent.UserId.Length is < 1 or > 450) return false;
        var existing = await FinanceQueries.ByIntent(db, intent.Id, ct);
        return existing is { Status: PaymentStatus.Paid or PaymentStatus.Refunded } &&
            existing.IntentId == intent.Id && existing.UserId == intent.UserId && existing.Amount == intent.Amount / 100m;
    }

    internal Task<CardPayment?> CreditCardAsync(CardIntent intent, CancellationToken ct)
    {
        if (!IsCaptured(intent) || intent.OperationId == Guid.Empty)
            return Task.FromResult<CardPayment?>(null);

        var amount = intent.Amount / 100m;
        return AtomicAsync<CardPayment>(async token =>
        {
            var now = Now;
            var changed = await db.Payments.Where(p => p.Id == intent.OperationId && p.UserId == intent.UserId &&
                    p.StripeId == intent.Id && p.Amount == amount && p.Status == PaymentStatus.Pending)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(p => p.Status, PaymentStatus.Paid)
                    .SetProperty(p => p.SettledAtUtc, now).SetProperty(p => p.UpdatedAtUtc, now), token);
            var paid = await FindPaymentAsync(intent.OperationId, intent.UserId, token);
            if (paid is null || paid.UserId != intent.UserId || paid.IntentId != intent.Id || paid.Amount != amount ||
                paid.Status is not (PaymentStatus.Paid or PaymentStatus.Refunded)) return null;
            if (changed == 1 && !await ApplyBalanceAsync(paid.UserId, paid.Amount - paid.Refunded, token)) return null;
            return paid;
        }, ct);
    }

    internal async Task<bool> RefundCardAsync(string intentId, long charged, long refunded, Guid? paymentId,
        string? userId, CancellationToken ct)
    {
        if (charged < 1 || refunded < 1 || refunded > charged || !FinancePolicy.IsGatewayId(intentId, "pi_"))
            return false;
        var amount = charged / 100m;
        var cumulative = refunded / 100m;
        var result = await AtomicAsync<CardPayment>(async token =>
        {
            // Serialize new cumulative amounts on the same payment row used by CreditCardAsync.
            // A delayed or duplicate notification has no timestamp or balance change to apply.
            var now = Now;
            var acquired = await db.Payments.Where(p => p.StripeId == intentId && p.Amount == amount &&
                    p.RefundedAmount < cumulative && (p.Status == PaymentStatus.Pending || p.Status == PaymentStatus.Paid) &&
                    (paymentId == null || p.Id == paymentId) && (userId == null || p.UserId == userId))
                .ExecuteUpdateAsync(setters => setters.SetProperty(p => p.UpdatedAtUtc, now), token);
            var payment = await FinanceQueries.ByIntent(db, intentId, token);
            if (payment is null || payment.IntentId != intentId || payment.Amount != amount ||
                paymentId.HasValue && payment.Id != paymentId || userId != null && payment.UserId != userId ||
                payment.Status == PaymentStatus.Failed) return null;
            // Stripe sends the total refunded so far. The difference is safe for retries and out-of-order events.
            if (payment.Refunded >= cumulative || payment.Status == PaymentStatus.Refunded) return payment;
            if (acquired != 1) return null;
            var changed = await db.Payments.Where(p => p.Id == payment.Id && p.UserId == payment.UserId &&
                    p.StripeId == intentId && p.Amount == amount && p.RefundedAmount == payment.Refunded &&
                    p.Status == payment.Status)
                .ExecuteUpdateAsync(setters =>
                {
                    setters.SetProperty(p => p.RefundedAmount, cumulative);
                    if (cumulative == amount) setters.SetProperty(p => p.Status, PaymentStatus.Refunded);
                }, token);
            if (changed != 1) return null;
            if (payment.Status == PaymentStatus.Paid &&
                !await ApplyBalanceAsync(payment.UserId, payment.Refunded - cumulative, token)) return null;
            return payment;
        }, ct);
        return result is not null;
    }
}
