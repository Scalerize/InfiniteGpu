using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Caching.Memory;

using static InfiniteGPU.Mcp.ServerSettings;

namespace InfiniteGPU.Mcp;

// A transfer handle is scoped to the owner, key and one exact artifact. No caller-supplied target is ever fetched.
internal sealed class Transfers(TimeProvider time) : IDisposable
{
    private sealed class Ticket(string subject, KeyInfo key, Uri address, bool upload, long limit, DateTimeOffset expires)
    {
        internal readonly string Subject = subject;
        internal readonly KeyInfo Key = key;
        internal readonly Uri Address = address;
        internal readonly bool Upload = upload;
        internal readonly long Limit = limit;
        internal readonly DateTimeOffset Expires = expires;
        internal int Busy;
    }

    private readonly MemoryCache _tickets = new(new MemoryCacheOptions { SizeLimit = MaxTransfers });
    internal void Project(Operation op, Principal principal, JsonObject result)
    {
        if (op.Results)
        {
            if (result["items"] is not JsonArray items) throw new ApiFailure(502);
            foreach (var item in items)
            {
                if (item?["outputs"] is not JsonObject outputs) throw new ApiFailure(502);
                foreach ((_, var value) in outputs)
                    if (value is JsonObject file && file.ContainsKey("url") && file.ContainsKey("format"))
                        Replace(principal, file, "url", upload: false);
            }
            return;
        }

        if (op.Input == Input.GroupUpload)
        {
            if (result["files"] is not JsonArray files) throw new ApiFailure(502);
            foreach (var file in files) Replace(principal, file?.AsObject() ?? throw new ApiFailure(502), "uploadUrl", upload: true);
        }
        else Replace(principal, result, op.Input == Input.TaskUpload ? "uploadUri" : "uploadUrl", upload: true);
    }

    private void Replace(Principal principal, JsonObject file, string field, bool upload)
    {
        if (!file.Remove(field, out var address) || address == null) throw new ApiFailure(502);
        file.Remove("headers");
        if (!Uri.TryCreate(address.GetValue<string>(), UriKind.Absolute, out var uri) ||
            uri.GetLeftPart(UriPartial.Authority) != StorageOrigin || uri.UserInfo.Length != 0 ||
            uri.Fragment.Length != 0 || uri.AbsoluteUri.Length > 8192) throw new ApiFailure(502);
        var query = QueryHelpers.ParseQuery(uri.Query);
        if (string.IsNullOrEmpty(query["sig"]) || query["sp"] != (upload ? "c" : "r") ||
            !DateTimeOffset.TryParse(query["se"], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var expires))
            throw new ApiFailure(502);
        var now = time.GetUtcNow();
        if (expires <= now) throw new ApiFailure(410);
        if (expires > now.AddMinutes(TransferMinutes)) expires = now.AddMinutes(TransferMinutes);
        long limit = Math.Min(file["maxBytes"]?.GetValue<long>() ?? MaxTransferBytes, MaxTransferBytes);
        if (limit <= 0) throw new ApiFailure(502);
        var id = RandomNumberGenerator.GetHexString(48);
        var ticket = new Ticket(principal.Subject, principal.Info, uri, upload, limit, expires);
        _tickets.Set(id, ticket, new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(expires - now));
        if (!_tickets.TryGetValue(id, out _)) throw new ApiFailure(503);
        file["transferId"] = id;
        file["transferExpiresUtc"] = expires;
        file["maxBytes"] = limit;
        file["method"] = upload ? "PUT" : "GET";
    }

    internal async Task CopyAsync(HttpClient client, Principal principal, string id, bool upload, long lengthOrOffset,
        Stream input, Stream output, Action<long> begin, CancellationToken ct)
    {
        if (id.Length != 48 || !_tickets.TryGetValue<Ticket>(id, out var item) || item == null ||
            item.Subject != principal.Subject ||
            item.Key != principal.Info || item.Upload != upload || item.Expires <= time.GetUtcNow())
            throw new ApiFailure(410);
        if (lengthOrOffset < 0 || lengthOrOffset > item.Limit || upload && lengthOrOffset == 0) throw new ApiFailure(413);
        if (Interlocked.Exchange(ref item.Busy, 1) != 0) throw new ApiFailure(409);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(TransferTimeoutSeconds));
            using var request = new HttpRequestMessage(upload ? HttpMethod.Put : HttpMethod.Get, item.Address);
            if (upload)
            {
                request.Content = new ExactContent(input, lengthOrOffset);
                request.Headers.Add("x-ms-blob-type", "BlockBlob");
                request.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Any);
            }
            else if (lengthOrOffset > 0) request.Headers.Range = new RangeHeaderValue(lengthOrOffset, null);

            using var reply = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!reply.IsSuccessStatusCode)
                throw new ApiFailure(reply.StatusCode switch
                {
                    HttpStatusCode.Forbidden or HttpStatusCode.NotFound => 410,
                    HttpStatusCode.Conflict or HttpStatusCode.PreconditionFailed => 409,
                    _ => 502
                });
            if (upload)
            {
                _tickets.Remove(id);
                begin(0);
                return;
            }

            var headers = reply.Content.Headers;
            if (headers.ContentLength is not > 0 || headers.ContentLength > item.Limit - lengthOrOffset ||
                lengthOrOffset > 0 && (reply.StatusCode != HttpStatusCode.PartialContent || headers.ContentRange?.From != lengthOrOffset))
                throw new ApiFailure(413);
            begin(headers.ContentLength.Value);
            await using var stream = await reply.Content.ReadAsStreamAsync(timeout.Token);
            await CopyExactlyAsync(stream, output, headers.ContentLength.Value, timeout.Token);
        }
        finally { Volatile.Write(ref item.Busy, 0); }
    }

    internal static async Task CopyExactlyAsync(Stream from, Stream to, long remaining, CancellationToken ct)
    {
        var pool = System.Buffers.ArrayPool<byte>.Shared;
        byte[] buffer = pool.Rent(65536);
        try
        {
            while (remaining > 0)
            {
                int read = await from.ReadAsync(buffer.AsMemory(0, (int)Math.Min(remaining, 65536)), ct);
                if (read == 0) throw new EndOfStreamException();
                await to.WriteAsync(buffer.AsMemory(0, read), ct);
                remaining -= read;
            }
        }
        finally { pool.Return(buffer, clearArray: true); }
    }

    private sealed class ExactContent(Stream stream, long length) : HttpContent
    {
        protected override bool TryComputeLength(out long size) { size = length; return true; }
        protected override Task SerializeToStreamAsync(Stream target, TransportContext? context) =>
            SerializeToStreamAsync(target, context, CancellationToken.None);
        protected override Task SerializeToStreamAsync(Stream target, TransportContext? context, CancellationToken ct) =>
            CopyExactlyAsync(stream, target, length, ct);
    }

    public void Dispose() => _tickets.Dispose();
}
