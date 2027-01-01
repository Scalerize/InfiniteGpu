using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using InfiniteGPU.Backend.Features.Auth.Infrastructure;
using Microsoft.Extensions.Logging;
using static InfiniteGPU.McpTests.Matrix;

namespace InfiniteGPU.McpTests;

internal sealed class Fixture : HttpMessageHandler
{
    internal static readonly string Key = ApiKeyProtector.Generate();
    internal static readonly string OtherKey = ApiKeyProtector.Generate();
    internal static readonly Guid OtherId = Guid.NewGuid();
    internal const string TaskId = "12345678-0000-4000-8000-000000000001";
    internal static readonly Guid KeyId = Guid.Parse("12345678-0000-4000-8000-000000000002");
    internal const string Chat = "chatcmpl-12345678000040008000000000000001";
    internal const string Text = "cmpl-12345678000040008000000000000001";
    internal const string Blob = "https://infinitegpu.blob.core.windows.net/test/artifact?";
    internal const string SigningMarker = "FixtureSignature";
    internal readonly LogGuard Logs = new();
    internal bool Limited, Revoked;
    internal int Created;
    internal readonly List<(HttpMethod Method, string Route)> Requests = [];
    private readonly Dictionary<string, JsonNode> _admissions = [];
    internal byte[] File = [4, 5, 6, 7];
    internal bool WrongOrigin, Expired, ConsumeBudget;
    internal HttpMessageInvoker? LocalService;
    internal Uri? LocalOrigin;
    private static JsonObject Response(string field, string value) => new() { [field] = value };
    internal JsonNode? LastBody { get; private set; }
    internal JsonNode? LastSubmission { get; private set; }
    internal int LastStatus { get; private set; }

    // Keep only a yes/no result. A failed assertion must not print a bearer, a signed URL or a request body.
    internal sealed class LogGuard : ILoggerProvider, ILogger
    {
        private int _leaked;
        internal bool Clean => Volatile.Read(ref _leaked) == 0;
        public ILogger CreateLogger(string categoryName) => this;
        public bool IsEnabled(LogLevel logLevel) => true;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public void Dispose() { }
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (ContainsSecret(formatter(state, exception)) || exception != null && ContainsSecret(exception.ToString()))
                Interlocked.Exchange(ref _leaked, 1);
        }

        private static bool ContainsSecret(string text) => text.Contains(Key) || text.Contains(OtherKey) ||
            text.Contains(SigningMarker) || text.Contains("private-test-input");
    }

    private HttpResponseMessage Reply(JsonNode body, HttpStatusCode code = HttpStatusCode.OK)
    {
        LastBody = body;
        LastStatus = (int)code;
        return new(code) { Content = JsonContent.Create(body) };
    }
    private string Link(bool upload)
    {
        string expiry = Uri.EscapeDataString(DateTimeOffset.UtcNow.AddMinutes(Expired ? -1 : 5).ToString("O"));
        return (WrongOrigin ? "https://unexpected.invalid/test?" : Blob) + "se=" + expiry +
            "&sig=" + SigningMarker + "&sp=" + (upload ? "c" : "r");
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken ct)
    {
        var uri = message.RequestUri!;
        if (LocalService != null)
        {
            Require(uri.Host == "api.infinite-gpu.scalerize.fr" && !uri.AbsolutePath.StartsWith("/mcp"),
                "Unexpected integration destination");
            Require(LocalOrigin?.IsLoopback == true, "Integration host must be local");
            message.RequestUri = new Uri(LocalOrigin!, uri.PathAndQuery);
            Require(message.RequestUri.IsLoopback, "Integration destination must be local");
            return await LocalService.SendAsync(message, ct);
        }
        string path = uri.AbsolutePath;
        if (uri.Host == "infinitegpu.blob.core.windows.net")
        {
            Require(message.Headers.Authorization == null && !message.Headers.Contains("Cookie"), "Credential reached storage");
            if (message.Method == HttpMethod.Put)
            {
                Require(message.Headers.GetValues("x-ms-blob-type").Single() == "BlockBlob", "File headers");
                File = await message.Content!.ReadAsByteArrayAsync(ct);
                return new(HttpStatusCode.Created);
            }
            int start = (int)(message.Headers.Range?.Ranges.Single().From ?? 0);
            var result = new HttpResponseMessage(start == 0 ? HttpStatusCode.OK : HttpStatusCode.PartialContent)
                { Content = new ByteArrayContent(File[start..]) };
            if (start > 0) result.Content.Headers.ContentRange = new(start, File.Length - 1, File.Length);
            return result;
        }
        Require(uri.Host == "api.infinite-gpu.scalerize.fr", "Unexpected public service");
        if (path.StartsWith("/v1/", StringComparison.Ordinal))
        {
            Require(message.Headers.Authorization?.ToString() == "Bearer " + Key, "Incorrect key");
            if (Revoked) return Reply(Response("error", Key), HttpStatusCode.Unauthorized);
        }
        else Require(message.Headers.Authorization == null, "Key leaked to public endpoint");
        Require(path != "/v1/key", "MCP must use the authenticated request scope for key information");
        Requests.Add((message.Method, path));
        if (message.Method == HttpMethod.Head) return new(HttpStatusCode.NoContent);
        var body = message.Content == null ? null : await message.Content.ReadFromJsonAsync<JsonObject>(ct);
        LastSubmission = body;
        if (path == "/api/pricing") return Reply(Response("version", "synthetic-1"));
        if (path == "/api/tasks/network-stats") return Reply(new JsonObject { ["connectedNodes"] = 2 });
        if (path.EndsWith("/inputs", StringComparison.Ordinal))
            return Reply(new JsonObject { ["uploadId"] = TaskId, ["uploadUrl"] = Link(true),
                ["headers"] = new JsonObject { ["x-ms-blob-type"] = "BlockBlob" }, ["maxBytes"] = 8 });
        if (path == "/v1/uploads") return Reply(new JsonObject { ["uploadGroup"] = TaskId,
            ["files"] = new JsonArray(new JsonObject { ["uploadId"] = TaskId, ["uploadUrl"] = Link(true) }) });
        if (path == "/v1/tasks/upload-url") return Reply(new JsonObject { ["blobUri"] = "artifact-reference", ["uploadUri"] = Link(true) });
        if (path.EndsWith("/quotes", StringComparison.Ordinal) || path.EndsWith("/training/quote", StringComparison.Ordinal))
            return Reply(new JsonObject { ["quoteId"] = "Q1", ["maximumUsd"] = "0.001" });
        if (path.EndsWith("/cancel", StringComparison.Ordinal))
            return Reply(new JsonObject { ["status"] = "cancelled", ["terminal"] = true });
        if (path == "/v1/runs/" + TaskId)
        {
            var result = Reply(new JsonObject { ["taskId"] = TaskId, ["status"] = "Completed",
                ["terminal"] = true, ["next"] = uri.Query.Length == 0 ? 32 : null,
                ["items"] = new JsonArray(new JsonObject { ["index"] = 0, ["outputs"] =
                    new JsonObject { ["file"] = new JsonObject { ["format"] = "npy", ["url"] = Link(false) } } }) });
            return result;
        }
        if (path.EndsWith("/runs", StringComparison.Ordinal) || path == "/v1/tasks/create" ||
            path.EndsWith("/completions", StringComparison.Ordinal))
        {
            Require(body != null, "Missing request");
            var replay = body!["taskId"]?.GetValue<string>() ?? message.Headers.GetValues("Idempotency-Key").Single();
            if (ConsumeBudget) return Reply(Response("error", Key), HttpStatusCode.PaymentRequired);
            bool completion = path.EndsWith("completions", StringComparison.Ordinal);
            if (completion)
                Require(message.Headers.GetValues("Prefer").Single() == "respond-async", "Deferred response required");
            var token = path + replay;
            if (path == "/v1/tasks/create" && body["run"] != null)
            {
                token = "/v1/runs" + replay;
                body.Remove("type");
                body["definition"]!["source"] = body["source"]!.DeepClone();
                body.Remove("source");
            }
            bool seen = _admissions.TryGetValue(token, out var saved);
            if (seen && !JsonNode.DeepEquals(body, saved)) return Reply(Response("error", Key), HttpStatusCode.Conflict);
            if (!seen) { _admissions[token] = body; Created++; }
            JsonObject receipt = completion ? new() { ["id"] = path.Contains("/chat/") ? Chat : Text, ["status"] = "queued" }
                : path == "/v1/tasks/create" ? new() { ["id"] = TaskId, ["apiKey"] = Key, ["status"] = "Pending" }
                : new() { ["taskId"] = TaskId, ["status"] = "Pending", ["replayed"] = seen, ["synthetic"] = true };
            var accepted = Reply(receipt, path == "/v1/tasks/create" ? HttpStatusCode.Created : HttpStatusCode.Accepted);
            accepted.Headers.RetryAfter = new(TimeSpan.FromSeconds(4));
            return accepted;
        }
        if (path.Contains("completions/")) return Reply(new JsonObject { ["id"] = path.Contains("/chat/") ? Chat : Text, ["choices"] = new JsonArray() });
        return Reply(new JsonObject { ["route"] = path, ["method"] = message.Method.Method });
    }
}
