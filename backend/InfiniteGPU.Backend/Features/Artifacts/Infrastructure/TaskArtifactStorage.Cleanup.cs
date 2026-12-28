using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;

namespace InfiniteGPU.Backend.Features.Artifacts.Infrastructure;

public sealed partial class TaskArtifactStorage
{
    // A pass always starts at the beginning. Deleting while following a continuation
    // token could miss entries. Concurrent or interrupted passes may safely overlap.
    internal async Task<int?> ClearRequesterBatchAsync(string owner, int take,
        Func<CancellationToken, Task<bool>> authorized, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(take, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(take, 256);
        string prefix = OwnerPrefix(owner);
        var page = new List<BlobItem>(take);
        try
        {
            var listing = _container.GetBlobsAsync(BlobTraits.None,
                _emulator ? BlobStates.None : BlobStates.Version, prefix, ct);
            await foreach (var portion in listing.AsPages(pageSizeHint: take))
            {
                page.AddRange(portion.Values.Take(take - page.Count));
                if (page.Count >= take) break;
            }
        }
        catch (RequestFailedException e) when (e.Status == 404 && e.ErrorCode == "ContainerNotFound")
        {
            // Even a missing container needs authorization before the review can close.
            page.Clear();
        }
        if (page.Count == 0) return await authorized(ct) ? 0 : null;
        foreach (var item in page)
        {
            ct.ThrowIfCancellationRequested();
            if (!item.Name.StartsWith(prefix, StringComparison.Ordinal) || item.Properties.ETag is not { } tag)
                throw new InvalidDataException("Unexpected object in requester storage.");
            var blob = _container.GetBlobClient(item.Name);
            bool historical = item.VersionId != null && item.IsLatestVersion == false;
            if (historical) blob = blob.WithVersion(item.VersionId);
            if (!await authorized(ct)) return null;
            await blob.DeleteIfExistsAsync(historical ? DeleteSnapshotsOption.None : DeleteSnapshotsOption.IncludeSnapshots,
                new BlobRequestConditions { IfMatch = tag }, ct);
        }
        return page.Count;
    }
}
