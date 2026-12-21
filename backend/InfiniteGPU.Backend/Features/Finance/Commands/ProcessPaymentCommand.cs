namespace InfiniteGPU.Backend.Features.Finance.Commands;

public sealed record ProcessPaymentCommand(string UserId, Guid RequestId, decimal Amount);
public sealed record ConfirmPaymentCommand(string UserId, Guid PaymentId);
public sealed record PaymentReceipt(Guid PaymentId, string Status, string? ClientSecret = null);
