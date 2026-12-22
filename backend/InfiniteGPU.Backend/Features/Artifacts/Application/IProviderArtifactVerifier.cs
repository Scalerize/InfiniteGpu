using InfiniteGPU.Backend.Features.Artifacts.Domain;

namespace InfiniteGPU.Backend.Features.Artifacts.Application;

public interface IProviderArtifactVerifier
{
    Task<bool> VerifyAsync(string owner, Guid lease, ProviderArtifact[] files, CancellationToken ct);
}

public sealed class ArtifactStorageUnavailableException()
    : Exception("Output storage is temporarily unavailable. Retry the same result.");
