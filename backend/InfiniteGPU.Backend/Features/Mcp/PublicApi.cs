using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using static InfiniteGPU.Mcp.ServerSettings;

namespace InfiniteGPU.Mcp;

internal sealed record KeyInfo(
    Guid KeyId,
    bool TemplatesOnly,
    bool Synthetic);
internal sealed class ApiFailure(int status, int? retry = null) : Exception
{
    internal int Status { get; } = status;
    internal int? Retry { get; } = retry;
}

internal sealed class PublicApi([FromKeyedServices("mcp")] HttpClient client, Transfers transfers, ILogger<PublicApi> logger)
{
    internal static SocketsHttpHandler Transport() => new()
    {
        UseCookies = false, AllowAutoRedirect = false, UseProxy = false, ActivityHeadersPropagator = null,
        MaxResponseDrainSize = 0, MaxConnectionsPerServer = MaxConcurrent,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5), ConnectTimeout = TimeSpan.FromSeconds(TimeoutSeconds)
    };

    internal async Task<JsonObject> InvokeAsync(Operation op, Principal principal, Submission input, CancellationToken ct)
    {
        if (op.Name == "key") return new JsonObject
        {
            ["status"] = 200, ["data"] = JsonSerializer.SerializeToNode(principal.Info, JsonSerializerOptions.Web)
        };
        using var request = new HttpRequestMessage(op.Method, new Uri(ApiOrigin + input.Path));
        if (op.Permission != Permission.Public) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", principal.Key);
        if (input.Replay != null) request.Headers.Add("Idempotency-Key", input.Replay);
        if (op.Completion && op.Effect == Effect.Run) request.Headers.Add("Prefer", "respond-async");
        if (input.Body is { } body) request.Content = JsonContent.Create(body);
        var started = Stopwatch.GetTimestamp();
        using var response = await SendAsync(request, op.Name, ct);
        var elapsed = Stopwatch.GetElapsedTime(started);
        var reply = new JsonObject { ["status"] = (int)response.StatusCode };
        if (Retry(response) is { } seconds) reply["retryAfterSeconds"] = seconds;
        else if (op.Effect == Effect.Run && !op.Completion) reply["retryAfterSeconds"] = 3;
        if (response.Headers.TryGetValues("X-InfiniteGPU-Task-Id", out var ids) &&
            Guid.TryParse(ids.FirstOrDefault(), out var taskId)) reply["taskId"] = taskId;
        if (response.Headers.Location is { IsAbsoluteUri: false } location &&
            location.OriginalString.StartsWith("/v1/", StringComparison.Ordinal) &&
            location.OriginalString.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '-'))
            reply["location"] = location.OriginalString;
        if (op.Method == HttpMethod.Head)
        {
            reply["data"] = new JsonObject { ["milliseconds"] = elapsed.TotalMilliseconds };
            return reply;
        }
        if (response.Content.Headers.ContentType?.MediaType != "application/json") throw new ApiFailure(502);
        await response.Content.LoadIntoBufferAsync(ResponseLimitBytes, ct);
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        if (await JsonNode.ParseAsync(stream, documentOptions: new JsonDocumentOptions
            { MaxDepth = 48, AllowDuplicateProperties = false }, cancellationToken: ct) is not JsonObject data)
            throw new ApiFailure(502);
        if (op.Effect == Effect.Upload || op.Results) transfers.Project(op, principal, data);
        if (op.Input == Input.Task)
        {
            // TaskDto carries the desktop's private fields. Return a public admission receipt only.
            var receipt = new JsonObject();
            foreach (var field in new[] { "id", "status", "estimatedCost", "synthetic", "type", "createdAt", "completionPercent" })
                if (data.Remove(field, out var property)) receipt[field] = property;
            data = receipt;
        }
        reply["data"] = data;
        return reply;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, string operation, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        int status = 0;
        try
        {
            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            status = (int)response.StatusCode;
            if (response.IsSuccessStatusCode) return response;
            using (response) throw new ApiFailure(status >= 400 ? status : 502, Retry(response));
        }
        finally
        {
            logger.LogInformation(new EventId(8701, "PublicApi"), "API operation {Operation} returned {Status} after {DurationMs} ms",
                operation, status, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
    }

    private static int? Retry(HttpResponseMessage response) =>
        response.Headers.RetryAfter?.Delta is { } delay ? (int)Math.Clamp(Math.Ceiling(delay.TotalSeconds), 1, 86400) : null;
}
