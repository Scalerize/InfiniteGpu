using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Buffers;
using System.Diagnostics;
using InfiniteGPU.ClientBridge;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.MobileProvider;

internal sealed class MobileArtifacts(HttpClient http, string token, string storageHost, PhoneDirect? direct = null,
    TransferMetrics? transfers = null)
{
    internal static HttpClient CreateClient(Uri origin) => new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.None
    }) { BaseAddress = origin, Timeout = TimeSpan.FromSeconds(30) };

    private bool IsStorage(Uri address) =>
        address.IsAbsoluteUri && address.Scheme == Uri.UriSchemeHttps && address.IsDefaultPort &&
        address.IdnHost == storageHost && address.UserInfo.Length == 0 && address.Fragment.Length == 0;

    private HttpRequestMessage Api(HttpMethod method, string path)
    {
        var request = new HttpRequestMessage(method, new Uri(http.BaseAddress!, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return request;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var expected = request.RequestUri;
        var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (response.RequestMessage?.RequestUri == expected && response.Content.Headers.ContentEncoding.Count == 0)
            return response;
        response.Dispose();
        throw new InvalidDataException("Unexpected artifact response.");
    }

    private async Task<HttpResponseMessage> OpenAsync(ArtifactAddress address, CancellationToken ct)
    {
        using var request = Api(HttpMethod.Get, address.ToString());
        var response = await SendAsync(request, ct).ConfigureAwait(false);
        if (response.StatusCode is not (HttpStatusCode.Redirect or HttpStatusCode.TemporaryRedirect)) return response;
        using (response)
        {
            if (response.Headers.Location is not { } target || !IsStorage(target))
                throw new InvalidDataException("Untrusted artifact destination.");
            // Build a fresh request, including neither the account credential nor cookies.
            using var storage = new HttpRequestMessage(HttpMethod.Get, target);
            return await SendAsync(storage, ct).ConfigureAwait(false);
        }
    }

    internal async Task<byte[]> DownloadAsync(ArtifactAddress address, int maxBytes, CancellationToken ct)
    {
        long started = transfers?.Start() ?? 0;
        using var response = await OpenAsync(address, ct).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentLength is not > 0 ||
            response.Content.Headers.ContentLength > maxBytes)
            throw new InvalidDataException("Invalid artifact length or status.");
        int length = checked((int)response.Content.Headers.ContentLength.Value);
        var data = GC.AllocateUninitializedArray<byte>(length);
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await stream.ReadExactlyAsync(data, ct).ConfigureAwait(false);
        if (await stream.ReadAsync(new byte[1], ct).ConfigureAwait(false) != 0)
            throw new InvalidDataException("Unexpected trailing artifact data.");
        transfers?.Complete(false, length, started);
        return data;
    }

    internal async Task CopyAsync(ArtifactAddress address, Stream target, long limit, Action<long, long> notify,
        CancellationToken ct)
    {
        long started = transfers?.Start() ?? 0;
        using var response = await OpenAsync(address, ct).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentLength is not long length ||
            length <= 0 || length > limit) throw new InvalidDataException("Invalid download size.");
        await using var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            long progress = 0;
            long previous = Stopwatch.GetTimestamp();
            notify(0, length);
            while (progress < length)
            {
                int count = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(length - progress, buffer.Length)), ct)
                    .ConfigureAwait(false);
                if (count == 0) throw new EndOfStreamException();
                await target.WriteAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);
                progress += count;
                if (Stopwatch.GetElapsedTime(previous).TotalMilliseconds >= 250)
                {
                    notify(progress, length);
                    previous = Stopwatch.GetTimestamp();
                }
            }
            if (await source.ReadAsync(buffer.AsMemory(0, 1), ct).ConfigureAwait(false) != 0)
                throw new InvalidDataException("Unexpected trailing bytes.");
            await target.FlushAsync(ct).ConfigureAwait(false);
            notify(length, length);
            transfers?.Complete(false, length, started);
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    internal async Task<OutputReceipt> UploadAsync(RegionLease lease, string name, byte[] output, CancellationToken ct)
    {
        var subtask = lease.Subtask;
        const TaskUploadFileType type = TaskUploadFileType.Output;
        var body = new UploadBody(subtask.TaskId, subtask.Id, lease.LeaseId, (int)type, name, "npy");
        using var request = Api(HttpMethod.Post, "/api/tasks/upload-url");
        request.Content = JsonContent.Create(body, ProviderJson.Default.UploadBody);
        using var response = await SendAsync(request, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var ticket = await ReadTicketAsync(response.Content, ct).ConfigureAwait(false);
        if (ticket is not { UploadUri: not null } || !IsStorage(ticket.UploadUri) ||
            ticket.ExpiresAtUtc <= DateTimeOffset.UtcNow ||
            !ArtifactReference.IsFor(ticket.BlobUri, subtask.TaskId, subtask.Id, type, name, "npy"))
            throw new InvalidDataException("Unexpected output ticket.");
        using var upload = new HttpRequestMessage(HttpMethod.Put, ticket.UploadUri);
        upload.Headers.Add("x-ms-blob-type", "BlockBlob");
        upload.Content = new ByteArrayContent(output);
        upload.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        long started = transfers?.Start() ?? 0;
        using var stored = await SendAsync(upload, ct).ConfigureAwait(false);
        if (stored.StatusCode != HttpStatusCode.Created) throw new InvalidDataException("Output was not stored.");
        transfers?.Complete(true, output.LongLength, started);
        if (direct != null) await direct.SendAsync(lease, output, ct).ConfigureAwait(false);
        return TensorFileResult.Create(name, ticket.BlobUri, Convert.ToHexStringLower(SHA256.HashData(output)),
            nameof(InferencePayloadType.Binary), "npy");
    }

    internal static async Task<UploadTicket?> ReadTicketAsync(HttpContent content, CancellationToken ct)
    {
        const int maximum = 32 << 10;
        var length = content.Headers.ContentLength;
        if (length is <= 0 or > maximum) throw new InvalidDataException("Invalid ticket size.");
        var buffer = ArrayPool<byte>.Shared.Rent(maximum + 1);
        try
        {
            await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            int total = 0;
            while (total <= maximum)
            {
                int count = await stream.ReadAsync(buffer.AsMemory(total, maximum + 1 - total), ct).ConfigureAwait(false);
                if (count == 0) break;
                total += count;
            }
            if (total is <= 0 or > maximum || length.HasValue && total != length)
                throw new InvalidDataException("Invalid ticket size.");
            return System.Text.Json.JsonSerializer.Deserialize(buffer.AsSpan(0, total), ProviderJson.Default.UploadTicket);
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }
}
