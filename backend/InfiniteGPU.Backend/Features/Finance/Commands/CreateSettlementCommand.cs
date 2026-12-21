namespace InfiniteGPU.Backend.Features.Finance.Commands;

public sealed record CreateSettlementCommand(string UserId, Guid RequestId, decimal Amount)
{
    // Supplied only from the authenticated principal, never from the posted body.
    internal string? SessionVersion { get; init; }
}
public sealed record SetupPayoutCommand(string UserId, string? Country);
public sealed record PayoutSetup(bool Ready, string? Url);
public sealed record SettlementReceipt(Guid SettlementId, string Status);
