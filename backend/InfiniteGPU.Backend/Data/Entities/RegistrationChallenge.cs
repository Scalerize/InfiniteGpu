namespace InfiniteGPU.Backend.Data.Entities;

internal sealed class RegistrationChallenge
{
    public required byte[] AddressHash { get; set; }
    public Guid Id { get; set; }
    public required byte[] ProtectedCode { get; set; }
    public int AttemptsLeft { get; set; }
    public DateTime ResendUtc { get; set; }
    public DateTime ExpiresUtc { get; set; }
}
