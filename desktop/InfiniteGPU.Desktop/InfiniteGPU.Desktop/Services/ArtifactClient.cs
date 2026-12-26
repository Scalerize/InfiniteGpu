using System;
using System.Buffers;
using System.Diagnostics;
using System.Security.Cryptography;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Desktop.Services;

/// <summary>Never forward credentials to a provider-supplied host. Only Azure receives a read SAS.</summary>
public sealed class ArtifactClient(HttpClient http, ExecutionSettings settings, TransferMetrics? metrics = null)
{
    public Task<byte[]> DownloadAsync(string reference, string? authToken, CancellationToken ct) =>
        ReadAsync(reference, authToken, settings.MaxInputMiB, ct);

    public Task<byte[]> DownloadModelAsync(string reference, string? authToken, CancellationToken ct) =>
        ReadAsync(reference, authToken, settings.MaxArtifactMiB, ct);

    internal Task<byte[]> DownloadGraphAsync(string reference, string? authToken, int maxBytes, CancellationToken ct) =>
        ReadAsync(reference, authToken, settings.MaxArtifactMiB, ct, fieldLimit: maxBytes);

    internal async Task<string> DownloadCompilationAsync(string reference, string destination, long diskBytes,
        string authToken, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await ReadAsync(reference, authToken, settings.MaxArtifactMiB, ct,
            destination: destination, fieldLimit: diskBytes, sourceHash: hash).ConfigureAwait(false);
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    internal Task DownloadMediaAsync(string reference, string destination, long? fieldLimit, string authToken, CancellationToken ct) =>
        ReadAsync(reference, authToken, settings.MaxInputMiB, ct, destination: destination, fieldLimit: fieldLimit);

    internal Task DownloadVerifiedAsync(PipelineActivation artifact, string destination, string authToken, CancellationToken ct) =>
        ReadAsync(artifact.FileUrl, authToken, settings.MaxArtifactMiB, ct, artifact, destination);

    private async Task<byte[]> ReadAsync(string reference, string? authToken, int maxMiB, CancellationToken ct,
        PipelineActivation? expected = null, string? destination = null, long? fieldLimit = null,
        IncrementalHash? sourceHash = null)
    {
        if (reference.Length > 8192 || !Uri.TryCreate(http.BaseAddress, reference, out var address))
            throw new InvalidDataException("Invalid artifact address.");
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lifetime.CancelAfter(TimeSpan.FromSeconds(settings.TransferSeconds));
        var token = lifetime.Token;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            bool internalApi = attempt == 0 && address.AbsolutePath == ArtifactReference.Path &&
                Uri.Compare(address, http.BaseAddress, UriComponents.SchemeAndServer, UriFormat.Unescaped,
                    StringComparison.OrdinalIgnoreCase) == 0;
            if (address.UserInfo.Length != 0 || !string.IsNullOrEmpty(address.Fragment) ||
                (!internalApi && !IsStorage(address)))
                throw new InvalidDataException("Artifact origin is not approved.");

            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            if (internalApi)
            {
                if (string.IsNullOrEmpty(authToken)) throw new UnauthorizedAccessException("Authentication required.");
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", authToken);
            }

            long start = Stopwatch.GetTimestamp();
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (internalApi && response.StatusCode is HttpStatusCode.Redirect or HttpStatusCode.TemporaryRedirect
                && response.Headers.Location is { IsAbsoluteUri: true } target)
            {
                address = target;
                continue;
            }

            response.EnsureSuccessStatusCode();
            var length = response.Content.Headers.ContentLength;
            int maximum = checked((int)Math.Min(maxMiB * 1048576L, fieldLimit ?? long.MaxValue));
            if (length < 0 || length > maximum) throw new InvalidDataException("Artifact exceeds the local limit.");
            await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            if (destination is not null)
            {
                long bytes = await StageAsync(stream, destination, Math.Min(maximum, fieldLimit ?? long.MaxValue),
                    length, expected, sourceHash, token).ConfigureAwait(false);
                metrics?.Record(false, bytes, Stopwatch.GetElapsedTime(start));
                return [];
            }
            if (length is long size)
            {
                var bytes = GC.AllocateUninitializedArray<byte>((int)size);
                await stream.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
                metrics?.Record(false, size, Stopwatch.GetElapsedTime(start));
                return bytes;
            }

            using var content = new MemoryStream();
            byte[] rented = ArrayPool<byte>.Shared.Rent(65536);
            try
            {
                int read;
                while ((read = await stream.ReadAsync(rented.AsMemory(), token).ConfigureAwait(false)) > 0)
                {
                    if (content.Length + read > maximum) throw new InvalidDataException("Artifact exceeds the local limit.");
                    content.Write(rented, 0, read);
                }
                metrics?.Record(false, content.Length, Stopwatch.GetElapsedTime(start));
                return content.ToArray();
            }
            finally { ArrayPool<byte>.Shared.Return(rented, clearArray: true); }
        }
        throw new InvalidDataException("Unexpected artifact redirect.");
    }

    // A media upload may have no Content-Length. Activations always carry a trusted byte count and hash.
    // CreateNew avoids overwriting any pre-existing file, even on failure or cancellation.
    private static async Task<long> StageAsync(Stream stream, string destination, long maximum, long? length,
        PipelineActivation? expected, IncrementalHash? sourceHash, CancellationToken ct)
    {
        if (maximum < 1 || length is <= 0 || length > maximum)
            throw new InvalidDataException("File input exceeds size limit.");
        if (expected != null && (expected.Bytes <= 0 || expected.Bytes > maximum ||
            length.HasValue && length.Value != expected.Bytes))
            throw new InvalidDataException("Intermediate artifact size mismatch.");

        long? exact = expected?.Bytes ?? length;
        long limit = exact ?? maximum;
        bool created = false;
        try
        {
            await using var target = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
            created = true;
            using var digest = expected == null ? null : IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] buffer = ArrayPool<byte>.Shared.Rent(131072);
            try
            {
                long total = 0;
                while (true)
                {
                    int count = (int)Math.Min(limit - total + 1, buffer.Length);
                    int n = await stream.ReadAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    if (n == 0) break;
                    total += n;
                    if (total > limit) throw new InvalidDataException("Artifact exceeds the expected size.");
                    digest?.AppendData(buffer.AsSpan(0, n));
                    sourceHash?.AppendData(buffer.AsSpan(0, n));
                    await target.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                }
                if (total == 0 || total < exact) throw new EndOfStreamException();
                if (expected != null &&
                    !Convert.ToHexString(digest!.GetHashAndReset()).Equals(expected.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Intermediate artifact failed integrity verification.");
                return total;
            }
            finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
        }
        catch
        {
            if (created) File.Delete(destination);
            throw;
        }
    }

    internal bool IsStorage(Uri address) =>
        address.Scheme == Uri.UriSchemeHttps && address.IsDefaultPort &&
        address.IdnHost.Equals(settings.StorageHost, StringComparison.OrdinalIgnoreCase)
        || http.BaseAddress?.IsLoopback == true && address.IsLoopback && address.Port == settings.LocalStoragePort &&
           address.Scheme == Uri.UriSchemeHttp && address.AbsolutePath.StartsWith("/devstoreaccount1/", StringComparison.Ordinal);
}
