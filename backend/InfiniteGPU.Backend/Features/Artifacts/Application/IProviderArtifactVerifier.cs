using InfiniteGPU.Backend.Features.Artifacts.Domain;

namespace InfiniteGPU.Backend.Features.Artifacts.Application;

public interface IProviderArtifactVerifier
{
    Task<bool> VerifyAsync(string owner, Guid lease, ProviderArtifact[] files, CancellationToken ct);
    // Older verifiers must never accept a result without verifying its actual total byte count.
    Task<bool> VerifyBoundedAsync(string owner, Guid lease, ProviderArtifact[] files, long maximumBytes, CancellationToken ct) =>
        Task.FromResult(false);
}

public sealed class ArtifactStorageUnavailableException()
    : Exception("Output storage is temporarily unavailable. Retry the same result.");
