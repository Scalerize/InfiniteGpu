using System;
using System.Buffers;
using System.Diagnostics;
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

    private async Task<byte[]> ReadAsync(string reference, string? authToken, int maxMiB, CancellationToken ct)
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
            int maximum = checked(maxMiB * 1048576);
            if (length < 0 || length > maximum) throw new InvalidDataException("Artifact exceeds the local limit.");
            await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            if (length is long n)
            {
                var bytes = GC.AllocateUninitializedArray<byte>((int)n);
                await stream.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
                metrics?.Record(false, n, Stopwatch.GetElapsedTime(start));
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

    internal bool IsStorage(Uri address) =>
        address.Scheme == Uri.UriSchemeHttps && address.IsDefaultPort &&
        address.IdnHost.Equals(settings.StorageHost, StringComparison.OrdinalIgnoreCase)
        || http.BaseAddress?.IsLoopback == true && address.IsLoopback && address.Port == settings.LocalStoragePort &&
           address.Scheme == Uri.UriSchemeHttp && address.AbsolutePath.StartsWith("/devstoreaccount1/", StringComparison.Ordinal);
}
