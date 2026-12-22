namespace InfiniteGPU.Backend.Features.Artifacts.Domain;

public readonly record struct ProviderArtifact(ArtifactAddress Address, long? ExpectedBytes);
