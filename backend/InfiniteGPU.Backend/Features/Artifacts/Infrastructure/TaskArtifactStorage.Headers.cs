using System.Net.Http.Headers;
using Azure;
using Azure.Storage.Blobs.Models;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Backend.Features.Artifacts.Infrastructure;

public sealed partial class TaskArtifactStorage
{
    internal readonly record struct SourceHeader(long Length, byte[] Bytes, ETag Version);

    internal async Task<SourceHeader> ReadHeaderAsync(ArtifactAddress key, string owner, long offset,
        int maximum, ETag? version, CancellationToken ct)
    {
        if (key.FileType != TaskUploadFileType.Input || offset < 0 || maximum < 1)
            throw new ArgumentException("Expected a bounded range of an input file.");
        try
        {
            var options = new BlobDownloadOptions
            {
                Range = new HttpRange(offset, maximum),
                Conditions = version == null ? null : new BlobRequestConditions { IfMatch = version.Value }
            };
            var response = await Resolve(key, owner, null).DownloadStreamingAsync(options, ct);
            using var download = response.Value;
            var details = download.Details;
            if (details.ContentLength < 1 || details.ContentLength > maximum ||
                !ContentRangeHeaderValue.TryParse(details.ContentRange, out var range) ||
                range.From != offset || range.To != offset + details.ContentLength - 1 ||
                range.Length is not (> 0 and <= int.MaxValue))
                throw new InvalidDataException("Invalid range for the uploaded input.");
            var bytes = GC.AllocateUninitializedArray<byte>((int)details.ContentLength);
            await download.Content.ReadExactlyAsync(bytes, ct);
            return new(range.Length.Value, bytes, details.ETag);
        }
        catch (RequestFailedException error) when (error.Status == 404)
        {
            throw new ArgumentException("A required file has not been uploaded for this task.");
        }
        catch (RequestFailedException error) when (error.Status is 412 or 416)
        {
            throw new ArgumentException("The uploaded input is empty or changed during inspection.");
        }
    }
}
