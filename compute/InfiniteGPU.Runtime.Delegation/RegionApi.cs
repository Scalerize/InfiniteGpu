using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Runtime.Delegation;

internal sealed class RegionSourceUnavailableException() : HttpRequestException(
    "The previous region no longer has reusable sources.", null, HttpStatusCode.PreconditionFailed);

/// <summary>Storage origins and credentials belong to the authenticated host, never to the submitted program.</summary>
public interface IRegionArtifacts
{
    bool IsStorage(Uri address);
    Task<byte[]> DownloadAsync(string reference, int limit, CancellationToken cancellation);

    // This optional transport is supplied by the signed-in host, never by submitted model code.
    ValueTask<IRegionDelivery?> BeginDeliveryAsync(Guid quote, Guid task, int[] lengths,
        Func<int, ReadOnlyMemory<byte>, int>? measuredLength, CancellationToken ct)
        => ValueTask.FromResult<IRegionDelivery?>(null);
}

public interface IRegionDelivery : IAsyncDisposable
{
    byte[]? Take(int index);
}

public sealed class RegionApi
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(allowIntegerValues: true) }, MaxDepth = 32
    };
    private readonly HttpClient _client;
    private readonly Func<string> _credential;
    internal IRegionArtifacts Artifacts { get; }

    /// <summary>The host supplies its API client with automatic redirects and cookies disabled.</summary>
    public RegionApi(HttpClient client, Func<string> credential, IRegionArtifacts artifacts)
    {
        if (client.BaseAddress is not { IsAbsoluteUri: true } host || host.UserInfo.Length != 0 ||
            !(host.Scheme == Uri.UriSchemeHttps && host.IsDefaultPort || host.Scheme == Uri.UriSchemeHttp && host.IsLoopback) ||
            client.DefaultRequestHeaders.Authorization != null)
            throw new ArgumentException("Expected a trusted API origin and per-request authorization.", nameof(client));
        _client = client;
        _credential = credential;
        Artifacts = artifacts;
    }

    internal static string Path(RunTarget target) => target switch
    {
        RunTarget.Personal => "/api/personal/tasks",
        RunTarget.Mixed => "/api/mixed/tasks",
        RunTarget.Network => "/api/tasks",
        _ => throw new ArgumentOutOfRangeException(nameof(target))
    };

    public async Task<RegionOffer> QuoteAsync(RunTarget target, RegionQuoteRequest limits, CancellationToken ct)
    {
        if (limits.MaxCalls is < 1 or > RegionLimits.CallCeiling ||
            limits.MaxOperations is < 1 or > RegionLimits.OperationCeiling ||
            limits.DurationSeconds is < 1 or > 600 ||
            limits.MaxTransferBytes is < 1 or > (2L << 30) ||
            limits.ScopeSha256 is not { Length: 64 } ||
            !limits.ScopeSha256.All(char.IsAsciiHexDigit))
            throw new ArgumentException("Invalid delegation limits.", nameof(limits));
        var quote = await SendAsync<RegionQuoteDto>(Path(target) + "/region-quote", limits, ct).ConfigureAwait(false);
        if (quote.Target != target || quote.ScopeSha256 != limits.ScopeSha256 ||
            quote.TrainingPhases != limits.TrainingPhases ||
            quote.MaxCalls is < 1 or > RegionLimits.CallCeiling ||
            quote.MaxOperations < quote.MaxCalls || quote.MaxOperations > RegionLimits.OperationCeiling ||
            limits.MaxCalls is int calls && calls != quote.MaxCalls ||
            limits.MaxOperations is int operations && operations != quote.MaxOperations ||
            limits.TrainingPhases && (quote.MaxCalls < 2 || quote.MaxOperations < 2) ||
            quote.RegionReuseVersion != RegionSourceDigests.Version || !quote.ReuseSources ||
            quote.ExpiresAtUtc <= DateTimeOffset.UtcNow || !Guid.TryParseExact(quote.QuoteId, "N", out var id) || id == Guid.Empty)
            throw new InvalidDataException("Invalid region quote.");
        return new RegionOffer(this, limits, quote, RegionBudget.FromQuote(quote, quote.MaxCalls));
    }

    private sealed record Upload(string BlobUri, Uri UploadUri, DateTimeOffset ExpiresAtUtc);
    private sealed record Refusal(string Error);
    private sealed record UploadRequest(Guid TaskId, Guid SubtaskId, TaskUploadFileType FileType, string InputName, string FileExtension);

    internal async Task<string> UploadAsync(string path, Guid taskId, Guid subtaskId, TaskUploadFileType type,
        string name, string extension, byte[] bytes, CancellationToken ct)
    {
        var ticket = await SendAsync<Upload>(path + "/upload-url",
            new UploadRequest(taskId, subtaskId, type, name, extension), ct).ConfigureAwait(false);
        if (!ArtifactReference.IsFor(ticket.BlobUri, taskId, subtaskId, type, name, extension) ||
            ticket.UploadUri is not { IsAbsoluteUri: true } || !Artifacts.IsStorage(ticket.UploadUri) ||
            ticket.ExpiresAtUtc <= DateTimeOffset.UtcNow)
            throw new InvalidDataException("Invalid region upload ticket.");
        using var request = new HttpRequestMessage(HttpMethod.Put, ticket.UploadUri);
        _ = _credential(); // A pending ticket cannot outlive an account switch.
        request.Content = new ByteArrayContent(bytes);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        request.Headers.Add("x-ms-blob-type", "BlockBlob");
        using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.Created || response.RequestMessage?.RequestUri != ticket.UploadUri)
            throw new InvalidDataException("Region upload failed.");
        return ticket.BlobUri;
    }

    internal async Task<T> SendAsync<T>(string path, object? body, CancellationToken ct) where T : class
    {
        using var response = await RequestAsync(path, body, ct).ConfigureAwait(false);
        await response.Content.LoadIntoBufferAsync(1024 * 1024, ct).ConfigureAwait(false);
        return await response.Content.ReadFromJsonAsync<T>(Json, ct).ConfigureAwait(false) ??
            throw new InvalidDataException("Missing region response.");
    }

    // Alongside reads, only the submission with fixed task ID and sequence and the
    // closure of that exact quote are idempotent.
    // Upload tickets, blob writes and new quotes are never retried here.
    internal Task<T> RecoverAsync<T>(string path, object? body, CancellationToken ct) where T : class
    {
        if (body != null && !path.EndsWith("/region", StringComparison.Ordinal))
            throw new InvalidOperationException("This operation cannot be replayed.");
        return RetryAsync(token => SendAsync<T>(path, body, token), metadata: true, ct);
    }

    internal Task<byte[]> DownloadResultAsync(string reference, int limit, CancellationToken ct) =>
        RetryAsync(token => Artifacts.DownloadAsync(reference, limit, token), metadata: false, ct);

    private static async Task<T> RetryAsync<T>(Func<CancellationToken, Task<T>> invoke, bool metadata, CancellationToken ct)
    {
        for (int attempt = 0; ; ++attempt)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var result = await invoke(ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                return result;
            }
            catch (Exception ex) when (attempt < 2 && !ct.IsCancellationRequested && CanRetry(ex, metadata))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(200 << attempt), ct).ConfigureAwait(false);
            }
        }
    }

    private static bool CanRetry(Exception error, bool metadata) => error switch
    {
        HttpRequestException { StatusCode: HttpStatusCode.RequestTimeout or HttpStatusCode.BadGateway or
            HttpStatusCode.GatewayTimeout or HttpStatusCode.ServiceUnavailable } => true,
        HttpRequestException { StatusCode: null, HttpRequestError: HttpRequestError.ConnectionError or
            HttpRequestError.NameResolutionError } => true,
        // A timeout or truncated response may have already consumed the authorized tensor bytes.
        HttpRequestException { StatusCode: null, HttpRequestError: HttpRequestError.ResponseEnded } or
            HttpIOException { HttpRequestError: HttpRequestError.ResponseEnded } or
            TaskCanceledException { InnerException: TimeoutException } => metadata,
        _ => false
    };

    private async Task<HttpResponseMessage> RequestAsync(string path, object? body, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!path.StartsWith("/api/", StringComparison.Ordinal)) throw new InvalidOperationException();
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, path);
        if (body != null) request.Content = JsonContent.Create(body, body.GetType(), options: Json);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _credential());
        request.Headers.Accept.Add(new("application/json"));
        var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (response.IsSuccessStatusCode && response.RequestMessage?.RequestUri == new Uri(_client.BaseAddress!, path))
            return response;
        if (response.StatusCode == HttpStatusCode.PreconditionFailed && body != null &&
            path.EndsWith("/region", StringComparison.Ordinal) &&
            response.RequestMessage?.RequestUri == new Uri(_client.BaseAddress!, path))
        {
            using (response)
            {
                await response.Content.LoadIntoBufferAsync(1024, ct).ConfigureAwait(false);
                var refusal = await response.Content.ReadFromJsonAsync<Refusal>(Json, ct).ConfigureAwait(false);
                if (refusal?.Error == RegionSourceReuse.Unavailable) throw new RegionSourceUnavailableException();
            }
        }
        response.Dispose();
        throw new HttpRequestException("Region API rejected the request.", null, response.StatusCode);
    }

    internal async Task CancelAsync(Guid task)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var response = await RequestAsync($"/api/tasks/{task:D}/cancel", new { }, timeout.Token).ConfigureAwait(false);
    }

    internal async Task CloseAsync(RunTarget target, string quoteId)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var path = Path(target) + "/region-close";
        var request = new RegionCloseRequest(quoteId);
        await RetryAsync(async token =>
        {
            using var response = await RequestAsync(path, request, token).ConfigureAwait(false);
            return true;
        }, metadata: true, timeout.Token).ConfigureAwait(false);
    }
}
