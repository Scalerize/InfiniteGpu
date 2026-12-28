namespace InfiniteGPU.Backend.Features.Artifacts.Domain;

public readonly record struct ProviderArtifact(ArtifactAddress Address, long? ExpectedBytes)
{
    // Filled only by the storage verifier. Provider JSON cannot supply these fields.
    internal string? VerifiedVersion { get; init; }
    internal DateTimeOffset? VerifiedExpiry { get; init; }
}
