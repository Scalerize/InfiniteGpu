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
    public Task<bool> VerifyAsync(string owner, Guid lease, ProviderArtifact[] files, CancellationToken ct) =>
        VerifyBoundedAsync(owner, lease, files, long.MaxValue, ct);

    public async Task<bool> VerifyBoundedAsync(string owner, Guid lease, ProviderArtifact[] files, long maximumBytes, CancellationToken ct)
    {
        if (maximumBytes <= 0 || files.Length == 0) return false;
        var remaining = maximumBytes;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(options.Value.OutputVerificationSeconds));
        try
        {
            await Parallel.ForAsync(0, files.Length, new ParallelOptions
            {
                CancellationToken = timeout.Token, MaxDegreeOfParallelism = options.Value.OutputVerificationConcurrency
            }, async (index, token) =>
            {
                var file = files[index];
                var verified = await storage.ConfirmVersionAsync(file.Address, owner, lease, file.ExpectedBytes, token);
                if (Interlocked.Add(ref remaining, -verified.Bytes) < 0)
                    throw new InvalidDataException("Combined outputs exceed the region transfer limit.");
                if (maximumBytes != long.MaxValue)
                    files[index] = file with
                    {
                        ExpectedBytes = verified.Bytes, VerifiedVersion = verified.ETag, VerifiedExpiry = verified.Expires
                    };
            });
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
