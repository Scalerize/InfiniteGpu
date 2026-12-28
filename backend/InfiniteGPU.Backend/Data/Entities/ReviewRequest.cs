namespace InfiniteGPU.Backend.Data.Entities;

public enum ReviewKind { AccountDeletion = 1, StudioContent = 2 }

/// <summary>Private support queue. No copy of a prompt, output, access token or email address.</summary>
public sealed class ReviewRequest
{
    public Guid Id { get; init; }
    public required string UserId { get; init; }
    public ReviewKind Kind { get; init; }
    public Guid? TaskId { get; init; }
    public DateTime RequestedAtUtc { get; init; }
    // Staff approval is never accepted from an app or API request.
    public DateTime? ApprovedAtUtc { get; set; }
    public DateTime? DrainStartedAtUtc { get; set; }
    public DateTime? NextAttemptUtc { get; set; }
    public DateTime? ResolvedAtUtc { get; set; }
}
