namespace InfiniteGPU.Backend.Features.Finance.Application;

public sealed record CardIntent(string Id, Guid OperationId, string UserId, long Amount, long Received,
    string Currency, string Status, string? ClientSecret);
public sealed record ConnectedAccount(string Id, bool PaymentsReady, bool Manual, string? Currency);
public sealed record Funding(string Id, Guid OperationId, string AccountId, long Amount,
    string Currency, bool Manual, long ReversedAmount);
public sealed record BankPayout(string Id, string AccountId, long Amount, string Currency, string Status,
    Guid? OperationId, string? TransferId);

public interface IFinanceGateway
{
    bool Ready { get; }
    Task<CardIntent> StartCardAsync(Guid id, string userId, long cents, CancellationToken ct);
    Task<CardIntent> ReadCardAsync(string stripeId, CancellationToken ct);
    Task<ConnectedAccount> OpenAccountAsync(string userId, string country, string? email, CancellationToken ct);
    Task<ConnectedAccount> ReadAccountAsync(string id, CancellationToken ct);
    Task<string> OnboardingAsync(string accountId, Uri returnUri, CancellationToken ct);
    Task<Funding> TransferAsync(Guid id, string accountId, long cents, bool manual, CancellationToken ct);
    Task<BankPayout?> PayoutAsync(Guid id, string transferId, string accountId, long cents, CancellationToken ct);
}

public sealed class GatewayException(bool definitelyDeclined = false)
    : Exception("The payment service did not confirm the operation.")
{
    public bool DefinitelyDeclined { get; } = definitelyDeclined;
}
