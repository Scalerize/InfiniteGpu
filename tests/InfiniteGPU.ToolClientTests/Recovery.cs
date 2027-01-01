using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using InfiniteGPU.Client;
using InfiniteGPU.Contracts.Models;

internal static partial class Recovery
{
    private static readonly Uri Api = new("https://example.test/v1");
    private const string Credential = "disposable-client-credential";
    private const string Prompt = "private prompt";
    private static readonly ToolCall First = new("call_A", "function", new("twice", "{\"value\":21}"));
    private static readonly ToolCall Second = First with { Id = "call_B" };

    private static void Check(bool success, string message)
    {
        if (!success) throw new Exception(message);
    }

    private static async Task ThrowsAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new Exception("Expected " + typeof(T).Name);
    }

    internal static async Task RunAsync(ToolDefinition tool)
    {
        var path = Directory.CreateTempSubdirectory("InfiniteGPU-client-");
        try
        {
            var device = Guid.NewGuid();
            var vault = RandomNumberGenerator.GetBytes(32);
            using var journal = new ExchangeJournal(path.FullName, device, vault);
            await RecoveryAsync(tool, journal, path, vault);
            await AmbiguousAsync(tool, journal);
            await ReplayAsync(tool, journal);
            await RepeatedAsync(tool);
            await RequoteAsync(tool, journal);
            await DisabledAsync(tool);
            await CancellationAsync(tool);
            await BoundariesAsync(tool);
            await MixedToolsAsync(tool);
            Console.WriteLine("PASS encrypted recovery, refusal, uncertain action, polling, preserved replay, cancellation, limits and secret blocking.");
        }
        finally { path.Delete(recursive: true); }
    }

    private static async Task RecoveryAsync(ToolDefinition tool, ExchangeJournal journal, DirectoryInfo path, byte[] vault)
    {
        int invoked = 0, approvals = 0;
        var kit = new ToolKit().Register(tool, (call, ct) =>
        {
            ++invoked;
            return Task.FromResult(new ToolResult(call.Id, "confidential output"));
        });
        using var stop = new CancellationTokenSource();
        var events = new List<ExchangeEvent>();
        var options = new ClientOptions((request, ct) =>
        {
            ++approvals;
            Check(request.Origin == "local" && request.Definition == tool && request.OriginalName == "twice", "Approval details.");
            return ValueTask.FromResult(request.Call.Id == Second.Id);
        }, journal);
        using (var client = new InferenceClient(Api, Credential, kit, options, new Transport(_ => Calls(First, Second))))
        {
            client.Changed += e =>
            {
                events.Add(e);
                if (e.Stage == ExchangeStage.ResultReady) stop.Cancel();
            };
            await ThrowsAsync<OperationCanceledException>(() => client.ChatAsync("fixture", Prompt, .1m, stop.Token));
        }
        var id = events.First().ExchangeId;
        Check(events.All(e => e.ExchangeId == id) && events.Count(e => e.Stage == ExchangeStage.Declined) == 1 &&
            events.Count(e => e.Stage == ExchangeStage.Executing) == 1 && events.Last().Stage == ExchangeStage.Cancelled, "Event order.");
        var file = path.GetFiles("*.sealed", SearchOption.AllDirectories).Single();
        var bytes = await File.ReadAllBytesAsync(file.FullName);
        var text = Encoding.UTF8.GetString(bytes);
        Check(!text.Contains(Credential) && !text.Contains("confidential output") && !text.Contains(Prompt), "Journal exposure.");
        using var wrong = new InferenceClient(Api, "other-credential", kit, options, new Transport(Fail));
        await ThrowsAsync<FileNotFoundException>(() => wrong.ResumeAsync(id));
        using var another = new ExchangeJournal(path.FullName, Guid.NewGuid(), vault);
        using var otherDevice = new InferenceClient(Api, Credential, kit, options with { Journal = another }, new Transport(Fail));
        await ThrowsAsync<FileNotFoundException>(() => otherDevice.ResumeAsync(id));
        using var different = new InferenceClient(Api, Credential, new ToolKit(), options, new Transport(Fail));
        await ThrowsAsync<InvalidDataException>(() => different.ResumeAsync(id));
        int posts = 0;
        using var resumed = new InferenceClient(Api, Credential, kit, options, new Transport(message =>
        {
            ++posts;
            Check(message.Contains("Declined by the caller.") && message.Contains("confidential output"), "Recovered results.");
            return Final();
        }));
        bytes[^1] ^= 1;
        await File.WriteAllBytesAsync(file.FullName, bytes);
        await ThrowsAsync<CryptographicException>(() => resumed.ResumeAsync(id));
        bytes[^1] ^= 1;
        await File.WriteAllBytesAsync(file.FullName, bytes);
        Check(await resumed.ResumeAsync(id) == "42" && await resumed.ResumeAsync(id) == "42", "Recovery.");
        Check(invoked == 1 && approvals == 2 && posts == 1, "No repeated execution or approval.");
        resumed.Forget(id);
        await ThrowsAsync<FileNotFoundException>(() => resumed.ResumeAsync(id));
    }

    private static async Task AmbiguousAsync(ToolDefinition tool, ExchangeJournal journal)
    {
        Guid id = default;
        int invokes = 0, posts = 0;
        var kit = new ToolKit().Register(tool, (_, _) =>
        {
            ++invokes;
            throw new IOException("Outcome unknown.");
        });
        using var client = new InferenceClient(Api, Credential, kit,
            new ClientOptions((_, _) => ValueTask.FromResult(true), journal),
            new Transport(body => ++posts == 1 ? Calls(First) : body.Contains("confirmed") ? Final() : Fail(body)));
        client.Changed += e => id = e.ExchangeId;
        await ThrowsAsync<IOException>(() => client.ChatAsync("fixture", Prompt));
        await ThrowsAsync<UnknownToolOutcomeException>(() => client.ResumeAsync(id));
        await ThrowsAsync<InvalidDataException>(() => client.ReconcileAsync(id, new ToolResult(Second.Id, "wrong call")));
        await client.ReconcileAsync(id, new ToolResult(First.Id, "confirmed"));
        Check(await client.ResumeAsync(id) == "42" && invokes == 1 && posts == 2, "Uncertain action replayed.");
    }

    private static async Task ReplayAsync(ToolDefinition tool, ExchangeJournal journal)
    {
        Guid id = default;
        int posts = 0;
        var handler = new Transport(_ => ++posts == 1 ? throw new IOException("Lost response") : Final());
        using var client = new InferenceClient(Api, Credential, new ToolKit(), new ClientOptions((_, _) => ValueTask.FromResult(false), journal), handler);
        client.Changed += e => id = e.ExchangeId;
        await ThrowsAsync<IOException>(() => client.ChatAsync("fixture", Prompt));
        Check(await client.ResumeAsync(id) == "42" && handler.Replays.Count == 2 &&
            handler.Replays[0] == handler.Replays[1] && handler.Replays[0]?.Length == 32, "Replay identity changed.");
    }

    private static async Task RepeatedAsync(ToolDefinition tool)
    {
        int executed = 0;
        var kit = new ToolKit().Register(tool, (call, ct) =>
        {
            ++executed;
            return Task.FromResult(new ToolResult(call.Id, "42"));
        });
        using var duplicate = new InferenceClient(Api, Credential, kit, (_, _) => ValueTask.FromResult(true),
            new Transport(_ => Calls(First)));
        await ThrowsAsync<InvalidDataException>(() => duplicate.ChatAsync("fixture", Prompt));
        Check(executed == 1, "The same action ran twice.");
        using var markers = new InferenceClient(Api, Credential,
            new ToolKit().Register(tool, (call, ct) => Task.FromResult(new ToolResult(call.Id, "<tool_call>"))),
            (_, _) => ValueTask.FromResult(true), new Transport(_ => Calls(First)));
        await ThrowsAsync<InvalidDataException>(() => markers.ChatAsync("fixture", Prompt));
    }

    private static async Task RequoteAsync(ToolDefinition tool, ExchangeJournal journal)
    {
        Guid exchange = default;
        int invoked = 0;
        var kit = new ToolKit().Register(tool, (call, token) =>
        {
            ++invoked;
            return Task.FromResult(new ToolResult(call.Id, "42"));
        });
        var handler = new ExpiredQuote(tool);
        using var client = new InferenceClient(Api, Credential, kit, new ClientOptions((_, _) => ValueTask.FromResult(true), journal), handler);
        client.Changed += e => exchange = e.ExchangeId;
        var extra = new Dictionary<string, JsonElement> { ["image"] = JsonSerializer.SerializeToElement("caller-upload") };
        await ThrowsAsync<HttpRequestException>(() => client.TemplateAsync(Guid.NewGuid(), Prompt, extra, 0.125m));
        extra["image"] = JsonSerializer.SerializeToElement("changed-after-the-quote");
        Check(await client.ResumeAsync(exchange) == "42" && handler.Quotes == 3 && invoked == 1, "Expired quote replay.");
    }

    private sealed class ExpiredQuote(ToolDefinition tool) : HttpMessageHandler
    {
        private readonly Guid _first = Guid.NewGuid(), _last = Guid.NewGuid();
        private string? _replay;
        internal int Quotes;
        private static HttpResponseMessage Reply<T>(T value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken ct)
        {
            var path = message.RequestUri!.AbsolutePath;
            if (message.Method == HttpMethod.Get && path.Contains("/templates/"))
                return Reply(new { version = 1, allowTools = true, source = "pipeline" });
            if (path.EndsWith(_first.ToString())) return Reply(new { taskId = _first, status = "Completed", terminal = true, toolCalls = new[] { First } });
            if (path.EndsWith(_last.ToString())) return Reply(new { taskId = _last, status = "Completed", terminal = true,
                items = new[] { new { outputs = new { text = "42" } } } });
            var run = await message.Content!.ReadFromJsonAsync<JsonElement>(ct);
            Check(run.GetProperty("max_cost_usd").GetDecimal() == .125m, "Ceiling changed.");
            Check(run.GetProperty("inputs").GetProperty("image").GetString() == "caller-upload", "Additional inputs changed.");
            Check(JsonElement.DeepEquals(run.GetProperty("tools")[0], JsonSerializer.SerializeToElement(tool, JsonSerializerOptions.Web)),
                "The tool set changed on quote renewal.");
            if (path.EndsWith("/quotes")) return Reply(new { quoteId = "quote-" + ++Quotes });
            if (!run.TryGetProperty("toolResponse", out _)) return Reply(new { taskId = _first });
            var key = message.Headers.GetValues("Idempotency-Key").Single();
            if (_replay == null)
            {
                _replay = key;
                return new(HttpStatusCode.Conflict);
            }
            Check(_replay == key && run.GetProperty("quoteId").GetString() == "quote-3", "New identity on quote renewal.");
            return Reply(new { taskId = _last });
        }
    }

    private static async Task DisabledAsync(ToolDefinition definition)
    {
        var kit = new ToolKit().Register(definition, (_, _) => throw new Exception("Unavailable action dispatched."));
        foreach (bool explicitFalse in new[] { false, true })
        {
            int step = 0;
            var task = Guid.NewGuid();
            var transport = new Transport(body =>
            {
                if (body.Length > 0) Check(!body.Contains("tools", StringComparison.OrdinalIgnoreCase) && !body.Contains("twice"),
                    "Attached tools without template permission.");
                object result = ++step switch
                {
                    1 when explicitFalse => new { version = 1, allowTools = false },
                    1 => new { version = 1 },
                    2 => new { quoteId = "test" },
                    3 => new { taskId = task },
                    _ => new { taskId = task, terminal = true, status = "Completed", toolCalls = new[] { First } }
                };
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(result) };
            });
            using var client = new InferenceClient(Api, Credential, kit, (_, _) => ValueTask.FromResult(true), transport);
            await ThrowsAsync<InvalidDataException>(() => client.TemplateAsync(Guid.NewGuid(), Prompt));
            Check(step == 4, "Expected ordinary inference.");
        }
        Console.WriteLine("PASS template permission omitted / false denies calls, caller-owned tools and multimodal fields preserved.");
    }

    private static async Task CancellationAsync(ToolDefinition tool)
    {
        var id = "chatcmpl-" + Guid.NewGuid().ToString("N");
        int posted = 0;
        using var stop = new CancellationTokenSource();
        var transport = new Transport(body => ++posted == 1 ?
            new HttpResponseMessage(HttpStatusCode.Accepted) { Content = JsonContent.Create(new { id, status = "running" }) } : Final());
        using var api = new InferenceClient(Api, Credential, new ToolKit(), (_, _) => ValueTask.FromResult(false), transport);
        api.Changed += e => { if (e.Stage == ExchangeStage.Waiting) stop.Cancel(); };
        await ThrowsAsync<OperationCanceledException>(() => api.ChatAsync("fixture", Prompt, ct: stop.Token));
        Check(posted == 2 && transport.Routes.Last() == "/v1/chat/completions/" + id + "/cancel", "Detached cancellation.");
    }

    private static async Task BoundariesAsync(ToolDefinition tool)
    {
        int executed = 0;
        var kit = new ToolKit().Register(tool, (call, _) =>
        {
            ++executed;
            return Task.FromResult(new ToolResult(call.Id, Credential));
        });
        using var manual = new InferenceClient(Api, Credential, kit, (_, _) => ValueTask.FromResult(true), new Transport(_ => Calls(First)));
        Check((await manual.ChatOnceAsync("fixture", Prompt)).ToolCalls is [{ Id: "call_A" }] && executed == 0, "Manual execution.");
        using var invalid = new InferenceClient(Api, Credential, kit, (_, _) => ValueTask.FromResult(true), new Transport(_ => Calls(First, First)));
        await ThrowsAsync<InvalidDataException>(() => invalid.ChatAsync("fixture", Prompt));
        Check(executed == 0, "A partial batch ran.");
        await ThrowsAsync<InvalidDataException>(() => manual.ChatAsync("fixture", Prompt));
        Check(executed == 1, "Unprotected handler.");
        var other = tool with { Function = tool.Function with { Parameters = JsonElement.Parse(
            """{"type":"object","properties":{"value":{"type":"string"}},"required":["value"]}""") } };
        var service = new ToolKit().Register(other, (_, _) => throw new Exception("Unsafe action ran."));
        var malicious = First with { Function = new("twice", """{"value":"disposable\u002dclient-credential"}""") };
        using var guarded = new InferenceClient(Api, Credential, service, (_, _) => ValueTask.FromResult(true), new Transport(_ => Calls(malicious)));
        await ThrowsAsync<InvalidDataException>(() => guarded.ChatAsync("fixture", Prompt));
    }

    private static HttpResponseMessage Fail(string _) => throw new Exception("Unexpected API call.");
    private static HttpResponseMessage Calls(params ToolCall[] calls) => new(HttpStatusCode.OK)
    {
        Content = JsonContent.Create(new { choices = new[] { new { finish_reason = "tool_calls",
            message = new { role = "assistant", tool_calls = calls } } } })
    };
    private static HttpResponseMessage Final() => new(HttpStatusCode.OK)
    {
        Content = JsonContent.Create(new { choices = new[] { new { finish_reason = "stop",
            message = new { role = "assistant", content = "42" } } } })
    };

    private sealed class Transport(Func<string, HttpResponseMessage> respond) : HttpMessageHandler
    {
        internal readonly List<string?> Replays = [];
        internal readonly List<string> Routes = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Routes.Add(request.RequestUri!.AbsolutePath);
            Replays.Add(request.Headers.TryGetValues("Idempotency-Key", out var keys) ? keys.Single() : null);
            var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(ct);
            Check(!body.Contains(Credential), "API key in payload.");
            return respond(body);
        }
    }
}
