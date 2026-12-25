using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using Azure.Storage;
using Azure.Storage.Blobs;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace InfiniteGPU.TrainingTests.Integration;

/// <summary>
/// A short-lived, in-memory blob HTTP endpoint on the test host. The actual upload authorization,
/// SAS creation, API redirects and desktop origin checks are exercised. No Azure service is contacted.
/// The endpoint only checks SAS presence and permission, not Azure's signature verification.
/// </summary>
internal sealed class LoopbackStorage
{
    private const string Account = "devstoreaccount1";
    private readonly ConcurrentDictionary<string, byte[]> _files = new(StringComparer.Ordinal);
    private readonly StorageSharedKeyCredential _credential = new(Account, Convert.ToBase64String(RandomNumberGenerator.GetBytes(64)));
    public int Count => _files.Count;
    private long _rangeBytes;
    private long _wholeBytes;
    public long RangeBytes => Interlocked.Read(ref _rangeBytes);
    public long WholeBytes => Interlocked.Read(ref _wholeBytes);
    private WebApplication? _application;

    public BlobServiceClient CreateClient()
    {
        if (!Uri.TryCreate(_application?.Urls.SingleOrDefault(), UriKind.Absolute, out var host) || !host.IsLoopback || host.Port == 0)
            throw new InvalidOperationException("Local storage only.");
        var options = new BlobClientOptions { Retry = { MaxRetries = 0 } };
        return new BlobServiceClient(new Uri(host, Account), _credential, options);
    }

    public void Map(WebApplication app)
    {
        _application = app;
        app.MapMethods($"/{Account}/{{**name}}", ["GET", "HEAD", "PUT"], ServeAsync);
    }

    private async Task<IResult> ServeAsync(HttpContext context, string name, CancellationToken token)
    {
        var request = context.Request;
        if (context.Connection.RemoteIpAddress is not { } address || !IPAddress.IsLoopback(address))
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        var auth = request.Headers.Authorization.ToString();
        if (auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("API credentials reached storage.");
        var localSdk = auth.StartsWith("SharedKey ", StringComparison.Ordinal);
        var headers = context.Response.Headers;
        headers.ETag = "\"training\"";
        headers.LastModified = DateTimeOffset.UtcNow.ToString("R");
        headers["x-ms-request-id"] = Guid.NewGuid().ToString();
        if (localSdk && request.Query["restype"] == "container" && request.Method == "PUT")
            return Results.StatusCode(StatusCodes.Status201Created);

        var operation = request.Method == "PUT" ? 'c' : 'r';
        if (!localSdk && (string.IsNullOrEmpty(request.Query["sig"]) ||
                          !request.Query["sp"].ToString().Contains(operation)))
            return Results.StatusCode(StatusCodes.Status403Forbidden);

        if (request.Method == "PUT")
        {
            if (request.ContentLength is not (> 0 and <= 1_048_576))
                return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            var buffer = new byte[request.ContentLength.Value];
            await request.Body.ReadExactlyAsync(buffer, token);
            return Results.StatusCode(_files.TryAdd(name, buffer)
                ? StatusCodes.Status201Created
                : StatusCodes.Status409Conflict);
        }

        if (!_files.TryGetValue(name, out var contents)) return Results.NotFound();
        if (request.Method == "GET")
        {
            if (System.Net.Http.Headers.RangeHeaderValue.TryParse(request.Headers.Range, out var range) &&
                range.Ranges.Single() is { From: { } from, To: { } to } && to < contents.LongLength && from <= to)
                Interlocked.Add(ref _rangeBytes, to - from + 1);
            else Interlocked.Add(ref _wholeBytes, contents.LongLength);
        }
        context.Response.ContentLength = contents.Length;
        headers["x-ms-blob-type"] = "BlockBlob";
        return request.Method == "HEAD"
            ? Results.Ok()
            : Results.Bytes(contents, "application/octet-stream", enableRangeProcessing: true);
    }
}
