namespace InfiniteGPU.Backend.Data.Entities;

public sealed class NewsletterRegistration
{
    public required string UserId { get; init; }
    public ApplicationUser User { get; init; } = null!;
    public DateTime CreatedUtc { get; init; }
    public DateTime? ConsentUtc { get; set; }
    public int Attempts { get; set; }
    // While claimed, the next eligible time is the lease expiry. Null means no work is pending.
    public DateTime? NextAttemptUtc { get; set; }
    public Guid? LeaseId { get; set; }
    public DateTime? SucceededUtc { get; set; }
    // Only the provider ID of a contact we created without marketing consent.
    public Guid? InitialContactId { get; set; }
}
