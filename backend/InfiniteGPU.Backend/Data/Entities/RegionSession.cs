namespace InfiniteGPU.Backend.Data.Entities;

/// <summary>Short-lived server quote. The first accepted call funds the remaining calls.</summary>
public sealed class RegionSession
{
    public Guid Id { get; set; }
    public required string UserId { get; set; }
    public RunTarget Target { get; set; }
    public required string ScopeSha256 { get; set; }
    public required string UnitPrice { get; set; }
    public int MaxCalls { get; set; }
    public int Sequence { get; set; }
    public int RemainingOperations { get; set; }
    public long RemainingBytes { get; set; }
    public decimal ReservedUsd { get; set; }
    public DateTime ExpiresAtUtc { get; set; }
    public DateTime? ClosedAtUtc { get; set; }
    public Guid? LastTaskId { get; set; }
}
