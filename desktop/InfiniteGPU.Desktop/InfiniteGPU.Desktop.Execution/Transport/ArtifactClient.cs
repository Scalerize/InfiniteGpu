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
using InfiniteGPU.ClientBridge;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Desktop.Services;

/// <summary>Interpret a bounded header and select one contiguous interval from an immutable artifact.</summary>
internal interface IArtifactWindow
{
    int HeaderBytes(ReadOnlySpan<byte> prefix);
    (int Offset, int Length) Select(ReadOnlySpan<byte> header, int total);
}

/// <summary>Never forward credentials to a provider-supplied host. Only Azure receives a read SAS.</summary>
public sealed class ArtifactClient(HttpClient http, ExecutionSettings settings, TransferMetrics? metrics = null)
{
    private const int ProbeBytes = 256;

    public Task<byte[]> DownloadAsync(string reference, string? authToken, CancellationToken ct) =>
        ReadAsync(reference, authToken, settings.MaxInputMiB, ct);

    internal Task AuthorizeRetainedInputAsync(string reference, string? authToken, CancellationToken ct) =>
        ReadAsync(reference, authToken, settings.MaxInputMiB, ct, authorizeOnly: true);

    internal Task<byte[]> DownloadWindowAsync(string reference, IArtifactWindow window, string? authToken, CancellationToken ct) =>
        ReadAsync(reference, authToken, settings.MaxInputMiB, ct, window: window);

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
        IncrementalHash? sourceHash = null, IArtifactWindow? window = null, bool authorizeOnly = false)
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
                (!internalApi && !IsStorage(address)) || authorizeOnly && !internalApi)
                throw new InvalidDataException("Artifact origin is not approved.");

            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            if (internalApi)
            {
                if (string.IsNullOrEmpty(authToken)) throw new UnauthorizedAccessException("Authentication required.");
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", authToken);
            }
            else if (window != null)
            {
                request.Headers.Range = new RangeHeaderValue(0, ProbeBytes - 1);
                request.Headers.AcceptEncoding.Add(new("identity"));
            }

            long start = Stopwatch.GetTimestamp();
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (internalApi && response.StatusCode is HttpStatusCode.Redirect or HttpStatusCode.TemporaryRedirect
                && response.Headers.Location is { IsAbsoluteUri: true } target)
            {
                if (authorizeOnly)
                {
                    if (target.UserInfo.Length != 0 || target.Fragment.Length != 0 || !IsStorage(target))
                        throw new InvalidDataException("Invalid retained artifact origin.");
                    return [];
                }
                address = target;
                continue;
            }

            response.EnsureSuccessStatusCode();
            if (authorizeOnly) throw new InvalidDataException("Retained artifact was not authorized.");
            var length = response.Content.Headers.ContentLength;
            int maximum = checked((int)Math.Min(maxMiB * 1048576L, fieldLimit ?? long.MaxValue));
            if (length < 0 || length > maximum) throw new InvalidDataException("Artifact exceeds the local limit.");
            if (window != null)
            {
                // A plain 200 is a complete, ordinary download. Once a range
                // was served, never retry without its immutable version.
                if (!internalApi && response.StatusCode == HttpStatusCode.PartialContent)
                    return await ReadWindowAsync(address, response, window, maximum, start, token).ConfigureAwait(false);
                if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentRange != null)
                    throw InvalidWindow();
            }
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

    private static InvalidDataException InvalidWindow() => new("Invalid or changed input artifact range.");

    // The signed URL is obtained once by the normal authenticated read and
    // never cached. Every subsequent range is conditional on the same strong ETag.
    private async Task<byte[]> ReadWindowAsync(Uri source, HttpResponseMessage initial, IArtifactWindow window,
        int maximum, long started, CancellationToken ct)
    {
        if (initial.Content.Headers.ContentRange?.Length is not long length || length <= 0 || length > maximum ||
            initial.Headers.ETag is not { IsWeak: false, Tag.Length: > 2 } tag)
            throw InvalidWindow();
        int total = (int)length;
        var prefix = new byte[Math.Min(total, ProbeBytes)];
        await CopyAsync(initial, started, 0, prefix).ConfigureAwait(false);
        if (prefix.Length == total) return prefix;

        int header = window.HeaderBytes(prefix);
        if (header <= 0 || header > total || header > ushort.MaxValue + 12) throw InvalidWindow();
        if (header > prefix.Length)
        {
            int previous = prefix.Length;
            Array.Resize(ref prefix, header);
            await FetchAsync(previous, prefix.AsMemory(previous)).ConfigureAwait(false);
        }
        var (offset, size) = window.Select(prefix.AsSpan(0, header), total);
        if (offset < header || offset > total || size < 0 || size > total - offset) throw InvalidWindow();
        var result = GC.AllocateUninitializedArray<byte>(size);
        int available = Math.Clamp(prefix.Length - offset, 0, size);
        if (available > 0) prefix.AsSpan(offset, available).CopyTo(result);
        if (available < size)
            await FetchAsync(offset + available, result.AsMemory(available)).ConfigureAwait(false);
        return result;

        async Task FetchAsync(int start, Memory<byte> buffer)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, source);
            request.Headers.AcceptEncoding.Add(new("identity"));
            request.Headers.Range = new RangeHeaderValue(start, start + buffer.Length - 1L);
            request.Headers.IfMatch.Add(tag);
            long begin = Stopwatch.GetTimestamp();
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            await CopyAsync(response, begin, start, buffer).ConfigureAwait(false);
        }

        async Task CopyAsync(HttpResponseMessage response, long begin, int start, Memory<byte> buffer)
        {
            var headers = response.Content.Headers;
            if (response.StatusCode != HttpStatusCode.PartialContent || response.Headers.ETag?.Equals(tag) != true ||
                response.RequestMessage?.RequestUri is { } origin && origin != source ||
                headers.ContentLength != buffer.Length || headers.ContentEncoding.Count != 0 ||
                headers.ContentRange is not { Unit: "bytes" } range || range.From != start ||
                range.To != start + buffer.Length - 1L || range.Length != total)
                throw InvalidWindow();
            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await stream.ReadExactlyAsync(buffer, ct).ConfigureAwait(false);
            if (await stream.ReadAsync(new byte[1], ct).ConfigureAwait(false) != 0) throw InvalidWindow();
            metrics?.Record(false, buffer.Length, Stopwatch.GetElapsedTime(begin));
        }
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
