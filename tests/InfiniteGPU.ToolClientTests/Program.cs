using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using InfiniteGPU.Client;
using InfiniteGPU.Contracts.Models;

var schema = JsonElement.Parse("""{"type":"object","properties":{"value":{"type":"integer"}},"required":["value"],"additionalProperties":false}""");
var tool = new ToolDefinition("function", new ToolFunction("twice",schema,"Double an integer."));
if (args is ["--measure"])
{
    await Measurements.RunAsync(tool);
    return;
}
int calls = 0;
var kit = new ToolKit().Register(tool, (call,ct) => {
    ct.ThrowIfCancellationRequested();
    calls++;
    var value = JsonElement.Parse(call.Function.Arguments).GetProperty("value").GetInt32();
    return Task.FromResult(new ToolResult(call.Id, (value * 2).ToString()));
});
using var api = new Simulation(tool);
using var client = new InferenceClient(new Uri("https://example.test/v1"),"disposable-tool-client-key",kit,
    (_,_) => ValueTask.FromResult(true), api);
var answer = await client.ChatAsync("fixture","Calculate",0.125m);
if (answer != "42" || calls != 155) throw new Exception("Lost a tool action across context windows.");
var template = await client.TemplateAsync(Guid.NewGuid(),"Calculate",0.125m);
if (template != "42" || calls != 156) throw new Exception("Template failed to use the result.");
try { await client.ChatAsync("invalid","No execution allowed."); throw new Exception("Invalid call accepted."); }
catch (InvalidDataException) when (calls == 156) { }
Console.WriteLine("PASS 155-step Chat loop, native template continuation, independent cost caps, invalid arguments blocked.");
await Recovery.RunAsync(tool);

sealed class Simulation(ToolDefinition definition) : HttpMessageHandler
{
    private int _step;
    private readonly HashSet<string> _keys = [];
    private readonly Guid _first = Guid.NewGuid(), _last = Guid.NewGuid();
    private static HttpResponseMessage Reply<T>(T body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (request.Headers.Authorization?.Scheme != "Bearer") throw new Exception("Missing authentication.");
        var route = request.RequestUri!.AbsolutePath;
        if (request.Headers.TryGetValues("Idempotency-Key",out var values) && !_keys.Add(values.Single()))
            throw new Exception("Reused key on distinct step.");
        var data = request.Content == null ? default : await request.Content.ReadFromJsonAsync<JsonElement>(ct);
        var call = new ToolCall("call_"+_step,"function",new("twice","{\"value\":21}"));
        if (route.EndsWith("/chat/completions"))
        {
            if (data.GetProperty("model").GetString() == "invalid")
                return Reply(new { choices = new[] { new { finish_reason="tool_calls",
                    message=new { role="assistant", tool_calls=new[]{call with {Function=new("twice","{}")}} } } } });
            var messages = data.GetProperty("messages");
            if (data.GetProperty("max_cost_usd").GetDecimal() != 0.125m || messages.GetArrayLength() > 240)
                throw new Exception("Incorrect limit.");
            if (_step > 0 && messages[messages.GetArrayLength()-1].GetProperty("content").GetString() != "42")
                throw new Exception("Missing function value.");
            if (++_step <= 155)
                return Reply(new { choices = new[] { new { finish_reason="tool_calls",
                    message=new { role="assistant", tool_calls=new[]{call} } } } });
            return Reply(new { choices = new[] { new {finish_reason="stop", message=new {role="assistant",content="42"} } } });
        }
        if (request.Method == HttpMethod.Get && route.Contains("/templates/")) return Reply(new { version=3, allowTools=true, source="language" });
        if (route.EndsWith("/quotes") || route.EndsWith("/runs"))
        {
            if (data.TryGetProperty("enabledTools", out _) || data.TryGetProperty("toolPolicy", out _) ||
                !JsonElement.DeepEquals(data.GetProperty("tools")[0], JsonSerializer.SerializeToElement(definition, JsonSerializerOptions.Web)))
                throw new Exception("Incorrect caller-provided tools.");
        }
        if (route.EndsWith("/quotes")) return Reply(new { quoteId="quoted" });
        if (route.EndsWith("/runs"))
        {
            if (data.GetProperty("max_cost_usd").GetDecimal() != .125m || data.GetProperty("quoteId").GetString() != "quoted")
                throw new Exception("Unbound quote.");
            if (!data.TryGetProperty("toolResponse",out var response)) return Reply(new { taskId=_first });
            var result = response.GetProperty("results")[0];
            if (result.GetProperty("content").GetString()!="42" || result.GetProperty("tool_call_id").GetString()!=call.Id)
                throw new Exception("Invalid tool result.");
            return Reply(new { taskId=_last });
        }
        if (route.EndsWith(_first.ToString())) return Reply(new {taskId = _first,terminal=true,status="Completed",toolCalls=new[]{call}});
        if (route.EndsWith(_last.ToString())) return Reply(new {taskId = _last,terminal=true,status="Completed",items=new[]{new {outputs=new {text="42"}}}});
        throw new Exception("Unexpected API operation.");
    }
}
