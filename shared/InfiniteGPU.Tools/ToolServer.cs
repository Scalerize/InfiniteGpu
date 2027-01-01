using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using InfiniteGPU.Contracts.Models;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace InfiniteGPU.Tools;

/// <summary>One user-selected MCP origin. Each call checks the current schema in the
/// same MCP session. The SDK negotiates discover/initialize and JSON/SSE.</summary>
public sealed class ToolServer
{
    private readonly Uri _endpoint;
    private readonly string? _bearer;
    private readonly HttpClient _client;
    public Uri Endpoint => _endpoint;
    public ToolServer(Uri endpoint, string? bearer = null) : this(endpoint, bearer, PublicHttp.Client) { }
    internal ToolServer(Uri endpoint, string? bearer, HttpClient client)
    {
        _endpoint = PublicHttp.Validate(endpoint);
        if (!string.IsNullOrEmpty(endpoint.Query)) throw new ToolException("Use an MCP address without a query string.");
        _bearer = bearer == null ? null : SearchCredential.CheckKey(bearer);
        _client = client;
    }

    private Task<McpClient> ConnectAsync(CancellationToken ct)
    {
        var http = new HttpClient(new McpRequests(_endpoint, _bearer, _client)) { Timeout = TimeSpan.FromSeconds(15) };
        var transport = new HttpClientTransport(new()
        {
            Endpoint = _endpoint,
            TransportMode = HttpTransportMode.StreamableHttp,
            EnableStandaloneGetStream = false,
            MaxReconnectionAttempts = 0
        }, http, loggerFactory: null, ownsHttpClient: true);
        return McpClient.CreateAsync(transport, new McpClientOptions
        {
            ClientInfo = new Implementation { Name = "InfiniteGPU", Version = "1" },
            Capabilities = new ClientCapabilities(),
            InitializationTimeout = TimeSpan.FromSeconds(10)
        }, cancellationToken: ct);
    }

    public async Task<ToolDefinition[]> ListAsync(CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(25));
        try
        {
            await using var client = await ConnectAsync(limit.Token).ConfigureAwait(false);
            return await ListAsync(client, limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (ToolException) { throw; }
        catch (Exception) { throw new ToolException("The MCP server could not list its tools."); }
    }

    private async Task<ToolDefinition[]> ListAsync(McpClient client, CancellationToken ct)
    {
        var definitions = new List<ToolDefinition>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        int bytes = 0;
        do
        {
            var page = await client.ListToolsAsync(new ListToolsRequestParams { Cursor = cursor }, ct).ConfigureAwait(false);
            foreach (var tool in page.Tools)
            {
                if (tool.Name.Length is 0 or > 128 || tool.Name.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-' or '.')) ||
                    !names.Add(tool.Name) || names.Count > 256)
                    throw new ToolException("This server has duplicate, invalid or too many tool names.");
                var parameters = tool.InputSchema;
                // Normalize only schema annotations. Never visit user property names or resolve references.
                if (parameters.ValueKind != JsonValueKind.Object || parameters.GetRawText().Length > 32768) continue;
                var node = JsonNode.Parse(parameters.GetRawText())!.AsObject();
                RemoveAnnotations(node);
                parameters = JsonElement.Parse(node.ToJsonString());
                try { ToolSchema.Validate(parameters); }
                catch (ArgumentException) { continue; }
                var definition = new ToolDefinition("function", new ToolFunction(tool.Name, parameters, tool.Description));
                string wire = JsonSerializer.Serialize(definition, ToolsJson.Default.ToolDefinition);
                if (wire.Length > 16384 || tool.Description?.Length > 2048) continue;
                _ = RequesterTools.SafeContent(wire, _bearer);
                bytes += Encoding.UTF8.GetByteCount(wire);
                if (bytes > 80 * 1024) throw new ToolException("This tool catalog exceeds the device limit.");
                definitions.Add(definition);
            }
            cursor = page.NextCursor;
            if (cursor != null && (cursor.Length > 1024 || !cursors.Add(cursor) || cursors.Count > 64))
                throw new ToolException("Invalid tool catalog pagination.");
        } while (cursor != null);
        return [.. definitions];
    }

    private static void RemoveAnnotations(JsonObject node)
    {
        node.Remove("$schema");
        node.Remove("examples");
        node.Remove("format");
        if (node["properties"] is JsonObject fields)
            foreach (var field in fields)
                if (field.Value is JsonObject schema) RemoveAnnotations(schema);
        if (node["items"] is JsonObject items) RemoveAnnotations(items);
    }

    public Task<ToolResult> InvokeAsync(ToolDefinition expected, ToolCall call, CancellationToken ct) =>
        InvokeAsync(expected, call, null, ct);

    public async Task<ToolResult> InvokeAsync(ToolDefinition expected, ToolCall call, string? parentExchange, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(35));
        bool submitted = false;
        try
        {
            var args = RequesterTools.Arguments(expected, call);
            await using var client = await ConnectAsync(limit.Token).ConfigureAwait(false);
            var definitions = await ListAsync(client, limit.Token).ConfigureAwait(false);
            var current = definitions.SingleOrDefault(d => d.Function.Name == expected.Function.Name);
            if (current == null || current.Function.Description != expected.Function.Description ||
                !JsonElement.DeepEquals(expected.Function.Parameters, current.Function.Parameters))
                throw new ToolException("Tool changed. Refresh and review it before continuing.");

            var request = new CallToolRequestParams
            {
                Name = current.Function.Name,
                Arguments = args.EnumerateObject().ToDictionary(p => p.Name, p => p.Value, StringComparer.Ordinal),
                Meta = parentExchange == null ? null : new JsonObject { ["infinitegpu.app/parentExchange"] = parentExchange }
            };
            submitted = true;
            var result = await client.CallToolAsync(request, limit.Token).ConfigureAwait(false);
            submitted = false;
            if (result.IsError == true) throw new ToolException("The MCP server reported an error.");
            string data = result.StructuredContent?.GetRawText() ??
                string.Join('\n', result.Content.OfType<TextContentBlock>().Select(block => block.Text));
            if (string.IsNullOrWhiteSpace(data)) throw new ToolException("This tool did not return plain text or JSON.");
            return new ToolResult(call.Id, RequesterTools.SafeContent(data, _bearer));
        }
        catch (ToolException) when (!submitted) { throw; }
        catch (OperationCanceledException) when (ct.IsCancellationRequested && !submitted) { throw; }
        catch (Exception) { throw new ToolException(submitted ? "The tool outcome is unknown. Check the service before retrying." :
            "The MCP service is unavailable.", submitted); }
    }

    private sealed class McpRequests(Uri endpoint, string? bearer, HttpClient http) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri != endpoint || request.Method != HttpMethod.Post && request.Method != HttpMethod.Delete)
                throw new ToolException("Unsupported MCP destination or transport.");
            using var outbound = new HttpRequestMessage(request.Method, endpoint) { Content = request.Content };
            foreach (var header in request.Headers)
                if (header.Key.StartsWith("Mcp-", StringComparison.OrdinalIgnoreCase) || header.Key is "Accept" or "User-Agent")
                    outbound.Headers.TryAddWithoutValidation(header.Key, header.Value);
            if (bearer != null) outbound.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            var response = await http.SendAsync(outbound, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            try
            {
                PublicHttp.RequireSuccess(response);
                if (response.StatusCode != System.Net.HttpStatusCode.NoContent && response.Content.Headers.ContentLength != 0)
                {
                    var source = response.Content;
                    var stream = await source.ReadAsStreamAsync(ct).ConfigureAwait(false);
                    var bounded = new StreamContent(new LimitedRead(stream, source));
                    foreach (var header in source.Headers) bounded.Headers.TryAddWithoutValidation(header.Key, header.Value);
                    response.Content = bounded;
                }
                return response;
            }
            catch { response.Dispose(); throw; }
        }
    }

    private sealed class LimitedRead(Stream source, HttpContent owner) : Stream
    {
        private int _remaining = PublicHttp.MaximumResponse;
        private int Count(int length)
        {
            _remaining -= length;
            if (_remaining < 0) throw new ToolException("The response was too large.");
            return length;
        }
        public override int Read(byte[] buffer, int offset, int count) =>
            Count(source.Read(buffer, offset, Math.Min(count, _remaining + 1)));
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) =>
            Count(await source.ReadAsync(buffer[..Math.Min(buffer.Length, _remaining + 1)], ct).ConfigureAwait(false));
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
        protected override void Dispose(bool disposing) { if (disposing) owner.Dispose(); base.Dispose(disposing); }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
