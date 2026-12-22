using Azure;
using InfiniteGPU.Backend.Features.Artifacts.Application;
using InfiniteGPU.Backend.Features.Artifacts.Domain;
using InfiniteGPU.Backend.Shared.Options;
using Microsoft.Extensions.Options;

namespace InfiniteGPU.Backend.Features.Artifacts.Infrastructure;

// Each output is create-only and scoped to the producing lease. Check metadata, never download
// the tensor. The storage SDK can retry transient failures within the shared deadline.
internal sealed class ProviderArtifactVerifier(TaskArtifactStorage storage, IOptions<AzureStorageOptions> options)
    : IProviderArtifactVerifier
{
    public async Task<bool> VerifyAsync(string owner, Guid lease, ProviderArtifact[] files, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(options.Value.OutputVerificationSeconds));
        try
        {
            await Parallel.ForEachAsync(files, new ParallelOptions
            {
                CancellationToken = timeout.Token, MaxDegreeOfParallelism = options.Value.OutputVerificationConcurrency
            }, async (file, token) =>
                await storage.ConfirmAsync(file.Address, owner, lease, file.ExpectedBytes, token));
            return true;
        }
        catch (InvalidDataException) { return false; }
        catch (RequestFailedException ex) when (ex.Status == 404 && ex.ErrorCode is "BlobNotFound" or null)
        {
            return false;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested &&
            ex is RequestFailedException or HttpRequestException or IOException or TimeoutException or OperationCanceledException)
        {
            throw new ArtifactStorageUnavailableException();
        }
    }
}
