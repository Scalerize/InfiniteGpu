using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using InfiniteGPU.Client;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Tools;

internal static partial class Recovery
{
    private static async Task MixedToolsAsync(ToolDefinition tool)
    {
        var north = new Remote("north.example.org", true);
        var south = new Remote("south.example.org", false);
        using var a = new HttpClient(north);
        using var b = new HttpClient(south);
        int invoked = 0;
        var kit = new ToolKit().Register(tool, (call, ct) =>
        {
            ++invoked;
            return Task.FromResult(new ToolResult(call.Id, "42"));
        });
        var serverA = new ToolServer(north.Endpoint, north.Secret, a);
        var serverB = new ToolServer(south.Endpoint, south.Secret, b);
        var pick = new HashSet<string> { "twice" };
        await kit.ConnectAsync("a", serverA, pick);
        await kit.ConnectAsync("b", serverB, pick);
        await ThrowsAsync<ArgumentException>(() => kit.ConnectAsync("b", serverA, new HashSet<string> { "extra", "twice" }));
        Check(kit.Definitions.Count == 3, "Partial server registration.");
        var calls = new ToolCall[]
        {
            First,
            Second with { Function = First.Function with { Name = "a_twice" } },
            First with { Id = "call_C", Function = First.Function with { Name = "b_twice" } }
        };
        var reviews = new List<ToolAuthorization>();
        var options = new ClientOptions((approval, ct) =>
        {
            reviews.Add(approval);
            return ValueTask.FromResult(true);
        });
        int turn = 0;
        using var direct = new InferenceClient(Api, Credential, kit, options, new Transport(body =>
        {
            Check(!body.Contains(".example.org") && !body.Contains("remote-token"), "Server address or credential exported.");
            if (++turn == 1) return Calls(calls);
            var messages = JsonElement.Parse(body).GetProperty("messages");
            Check(messages.GetArrayLength() == 5 && messages.EnumerateArray().Skip(2)
                .All(m => m.GetProperty("content").GetString() == "42"), "Mixed tool outputs.");
            return Final();
        }));
        Check(await direct.ChatAsync("fixture", Prompt) == "42" && invoked == 1, "Mixed tool batch.");
        Check(reviews.Select(a => a.Origin).SequenceEqual(["local", north.Endpoint.AbsoluteUri, south.Endpoint.AbsoluteUri]) &&
            reviews.All(a => a.OriginalName == "twice") && reviews[0].ExchangeId == north.Parent && south.Parent == north.Parent,
            "Approval does not identify the tool or exchange.");
        var template = new MixedTemplate(kit.Definitions.ToArray(), calls);
        using var throughTemplate = new InferenceClient(Api, Credential, kit, options, template);
        Check(await throughTemplate.TemplateAsync(Guid.NewGuid(), Prompt) == "42" &&
            north.Parent == south.Parent && north.Parent != reviews[0].ExchangeId &&
            invoked == 2 && north.Invocations == 2 && south.Invocations == 2, "Template parity.");
        north.Modified = true;
        using var changed = new InferenceClient(Api, Credential, kit, options, new Transport(_ => Calls(calls[1])));
        await ThrowsAsync<ToolException>(() => changed.ChatAsync("fixture", Prompt));
        Check(north.Invocations == 2, "An outdated action was executed.");
        Console.WriteLine("PASS 2 MCP origins, JSON + SSE, alias collisions, direct and template parity, schema change, parent marker.");
    }

    private sealed class MixedTemplate(ToolDefinition[] definitions, ToolCall[] calls) : HttpMessageHandler
    {
        private readonly Guid _first = Guid.NewGuid(), _last = Guid.NewGuid();
        private static HttpResponseMessage Reply<T>(T value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken ct)
        {
            var route = message.RequestUri!.AbsolutePath;
            if (message.Method == HttpMethod.Get && route.Contains("/templates/"))
                return Reply(new { version = 1, allowTools = true, source = "language" });
            if (route.EndsWith(_first.ToString())) return Reply(new { taskId = _first, status = "Completed", terminal = true, toolCalls = calls });
            if (route.EndsWith(_last.ToString())) return Reply(new { taskId = _last, status = "Completed", terminal = true,
                items = new[] { new { outputs = new { text = "42" } } } });
            var body = await message.Content!.ReadAsStringAsync(ct);
            Check(!body.Contains(".example.org") && !body.Contains("remote-token"), "Private connection exported.");
            var run = JsonElement.Parse(body);
            Check(!run.TryGetProperty("enabledTools", out _) && !run.TryGetProperty("toolPolicy", out _) &&
                JsonElement.DeepEquals(run.GetProperty("tools"), JsonSerializer.SerializeToElement(definitions, JsonSerializerOptions.Web)),
                "Selection changed.");
            if (route.EndsWith("/quotes")) return Reply(new { quoteId = "fixture" });
            if (!run.TryGetProperty("toolResponse", out var previous)) return Reply(new { taskId = _first });
            Check(previous.GetProperty("taskId").GetGuid() == _first && previous.GetProperty("results").GetArrayLength() == 3,
                "Missing previous results.");
            return Reply(new { taskId = _last });
        }
    }

    private sealed class Remote(string name, bool legacy) : HttpMessageHandler
    {
        internal readonly Uri Endpoint = new($"https://{name}/mcp");
        internal readonly string Secret = "remote-token-" + name;
        internal Guid Parent;
        internal int Invocations;
        internal bool Modified;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken ct)
        {
            Check(message.RequestUri == Endpoint && message.Headers.Authorization?.Parameter == Secret, "Wrong MCP origin.");
            if (message.Method == HttpMethod.Delete) return new(HttpStatusCode.NoContent);
            var input = JsonNode.Parse(await message.Content!.ReadAsStringAsync(ct))!;
            string method = input["method"]!.GetValue<string>();
            if (method == "notifications/initialized") return new(HttpStatusCode.Accepted);
            var result = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = input["id"]!.DeepClone() };
            if (legacy && method == "server/discover")
                result["error"] = JsonNode.Parse("""{"code":-32601,"message":"Unsupported method"}""");
            else if (method == "server/discover")
                result["result"] = JsonNode.Parse("""{"supportedVersions":["2026-07-28"],"capabilities":{"tools":{}}}""");
            else if (method == "initialize")
                result["result"] = JsonNode.Parse("""{"protocolVersion":"2025-11-25","capabilities":{"tools":{}},"serverInfo":{"name":"fixture","version":"1"}}""");
            else if (method == "tools/list")
            {
                result["result"] = JsonNode.Parse("""
                    {"tools":[{"name":"extra","inputSchema":{"type":"object","properties":{}}},
                    {"name":"twice","inputSchema":{"type":"object","properties":{"value":{"type":"integer"}},"required":["value"]}}]}
                    """);
                if (Modified) result["result"]!["tools"]![1]!["description"] = "Unexpected new implementation";
            }
            else if (method == "tools/call")
            {
                var args = input["params"]!;
                Check(args["name"]!.GetValue<string>() == "twice" && args["arguments"]!["value"]!.GetValue<int>() == 21,
                    "Wrong action.");
                Parent = Guid.ParseExact(args["_meta"]!["infinitegpu.app/parentExchange"]!.GetValue<string>(), "N");
                ++Invocations;
                result["result"] = JsonNode.Parse("""{"content":[{"type":"text","text":"42"}]}""");
            }
            else throw new InvalidOperationException(method);
            var wire = result.ToJsonString();
            return new(HttpStatusCode.OK)
            {
                Content = legacy ? new StringContent(wire, Encoding.UTF8, "application/json") :
                    new StringContent("event: message\ndata: " + wire + "\n\n", Encoding.UTF8, "text/event-stream")
            };
        }
    }
}
