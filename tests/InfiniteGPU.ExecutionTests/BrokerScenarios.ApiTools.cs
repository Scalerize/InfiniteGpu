using System.Net;
using System.Text.Json;
using InfiniteGPU.Backend.Features.OpenAI.Domain;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Transport;
using InfiniteGPU.Contracts.Models;
using Microsoft.AspNetCore.Builder;

namespace InfiniteGPU.ExecutionTests;

internal sealed partial class BrokerScenarios
{
    private async Task ToolCallsAsync(WebApplication app, HttpClient http)
    {
        ToolFormats();
        var parameters = JsonSerializer.SerializeToElement(new
        {
            type = "object", properties = new { city = new { type = "string", minLength = 1, maxLength = 20 } },
            required = new[] { "city" }, additionalProperties = false
        });
        var definition = new ToolDefinition("function", new ToolFunction("weather", parameters));
        ToolDefinition[] tools = [definition];
        var user = new { role = "user", content = "weather" };
        var turns = new[] { new ChatTurn("user", JsonSerializer.SerializeToElement(user.content)) };
        var model = CompletionModel.Find(ChatModel);
        var prompt = ToolProtocol.Render(ChatModel, model.Revision, turns, tools);
        Require(prompt.Contains("<tools>\n") && prompt.Contains("\"name\":\"weather\"") &&
            prompt.EndsWith("<|im_start|>user\nweather<|im_end|>\n<|im_start|>assistant\n", StringComparison.Ordinal));
        var request = new { model = ChatModel, messages = new[] { user }, tools, worker_count = 1, max_tokens = 64 };
        var stream = new { request.model, request.messages, tools, request.worker_count, request.max_tokens,
            stream = true, stream_options = new { include_usage = true } };
        using var list = await ApiAsync(http, "/v1/models");
        var catalog = (await JsonAsync(list)).GetProperty("data");
        foreach (var item in catalog.EnumerateArray())
        {
            var pinned = CompletionModel.Find(item.GetProperty("id").GetString());
            var capabilities = item.GetProperty("capabilities");
            Require((capabilities.TryGetProperty("tools", out var enabled) && enabled.GetBoolean()) ==
                ToolProtocol.Supports(pinned.Id, pinned.Revision));
        }

        await ErrorAsync(http, TextRoute, HttpStatusCode.BadRequest, new { model = Model, prompt = "test", tools });
        await ErrorAsync(http, ChatRoute, HttpStatusCode.BadRequest, new { model = Model, request.messages, tools });
        await ErrorAsync(http, ChatRoute, HttpStatusCode.BadRequest, new { request.model, request.messages, tools, stop = "x" });
        await ErrorAsync(http, ChatRoute, HttpStatusCode.BadRequest, new { request.model, request.messages,
            tools = new[] { definition, definition } });
        await ErrorAsync(http, ChatRoute, HttpStatusCode.BadRequest, new { request.model, request.messages, tools,
            tool_choice = new { type = "function", function = new { name = "other" } } });
        foreach (var invalid in new[]
        {
            definition with { Type = "mcp" },
            definition with { Function = definition.Function with { Name = "x/" } },
            definition with { Function = definition.Function with { Strict = true } },
            definition with { Function = definition.Function with
                { Parameters = JsonDocument.Parse("""{"type":"object","$ref":"https://example.invalid"}""").RootElement.Clone() } },
            definition with { Function = definition.Function with
                { Parameters = JsonSerializer.SerializeToElement(new { type = "object", required = new[] { "absent" } }) } }
        })
            await ErrorAsync(http, ChatRoute, HttpStatusCode.BadRequest,
                new { request.model, request.messages, tools = new[] { invalid } });

        const string firstCall = "<tool_call>\n{\"name\":\"weather\",\"arguments\":{\"city\":\"Évry 🌤️\"}}\n</tool_call>";
        const string secondCall = "<tool_call>\n{\"name\":\"weather\",\"arguments\":{\"city\":\"Tours\"}}\n</tool_call>";
        const string multiple = firstCall + "\n" + secondCall;
        var id = Guid.NewGuid();
        var named = ToolProtocol.Extract(id, firstCall, "stop", tools, "function:weather");
        Require(named is { Length: 1 } && ToolProtocol.Extract(id, "ordinary text", "stop", tools) == null &&
            ToolProtocol.Extract(id, "Example: " + firstCall, "stop", tools) == null);
        foreach (var (value, reason, choice, parallel) in new[]
        {
            (firstCall, "length", "auto", true), (firstCall[..^4], "stop", "auto", true),
            (firstCall.Replace("weather", "other"), "stop", "auto", true),
            (firstCall.Replace("city", "other"), "stop", "auto", true),
            (firstCall.Replace("\"city\":", "\"city\":\"x\",\"city\":"), "stop", "auto", true),
            (firstCall, "stop", "none", true), ("No.", "stop", "required", true),
            (multiple, "stop", "auto", false), (multiple, "stop", "function:weather", true)
        })
        {
            try { ToolProtocol.Extract(id, value, reason, tools, choice, parallel); }
            catch (CompletionError error) when (error.Status == 422) { continue; }
            throw new InvalidOperationException("An invalid model tool result was accepted.");
        }

        const string key = "chat-tools-test";
        using var response = await ApiAsync(http, ChatRoute, stream, replay: key, headers: true);
        Require(response.StatusCode == HttpStatusCode.OK, $"Tool stream returned {response.StatusCode}.");
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(_ct));
        Require((await EventAsync(reader))?.GetProperty("choices")[0].GetProperty("delta").GetProperty("role").GetString() == "assistant");
        var matching = ApiAsync(http, ChatRoute, request, replay: key);
        var group = await AssignAsync(app, 1);
        await using var session = await TicketsAsync(app, group);
        await ConnectAsync(session, group, expectedPrompt: prompt);
        await BeginAsync(session, group);
        await session.Controls[0].SendJsonAsync(MessageKind.Progress,
            new ClusterProgress("inference", 21, 64, 0, Text: firstCall), _ct);
        await session.Controls[0].SendJsonAsync(MessageKind.Progress,
            new ClusterProgress("inference", 42, 64, 0, Text: multiple), _ct);
        var report = Results(group, [])[0] with
        {
            Calls = 43, TokenCount = 42, Text = multiple, Usage = new GenerationUsage(1, [42], ["stop"], [1], [43])
        };
        await CompleteAsync(session, group, [report], Task.Delay(250, _ct), sentProgress: true);
        var delta = (await EventAsync(reader))!.Value.GetProperty("choices")[0].GetProperty("delta");
        CompletionFields(delta, "tool_calls");
        var events = delta.GetProperty("tool_calls");
        Require(events.GetArrayLength() == 2 && events[1].GetProperty("index").GetInt32() == 1);
        Require((await EventAsync(reader))?.GetProperty("choices")[0].GetProperty("finish_reason").GetString() == "tool_calls");
        Require((await EventAsync(reader))?.GetProperty("usage").GetProperty("total_tokens").GetInt32() == 43);
        Require(await EventAsync(reader) == null);
        using var twin = await matching;
        var saved = await JsonAsync(twin);
        using var get = await ApiAsync(http, Present(response.Headers.Location).OriginalString);
        Require(JsonElement.DeepEquals(await JsonAsync(get), saved));
        var message = saved.GetProperty("choices")[0].GetProperty("message");
        var calls = message.GetProperty("tool_calls").Deserialize<ToolCall[]>(JsonSerializerOptions.Web)!;
        Require(message.GetProperty("content").ValueKind == JsonValueKind.Null && calls.Length == 2 &&
            calls[0].Id != calls[1].Id && calls[0].Function.Arguments.Contains("Évry 🌤️") &&
            calls[0].Id == events[0].GetProperty("id").GetString() && calls[1].Id == events[1].GetProperty("id").GetString());
        await ErrorAsync(http, ChatRoute, HttpStatusCode.Conflict,
            new { request.model, request.messages, tools, request.worker_count, request.max_tokens, parallel_tool_calls = false },
            replay: key);
        var a = new { role = "tool", tool_call_id = calls[0].Id, content = "16" };
        var b = new { role = "tool", tool_call_id = calls[1].Id, content = "19" };
        foreach (object[] invalid in new object[][] { [user, a], [user, message, a],
            [user, message, b, a], [user, message, a, a] })
            await ErrorAsync(http, ChatRoute, HttpStatusCode.BadRequest, new { request.model, tools, messages = invalid });
        using var next = await ApiAsync(http, ChatRoute, new { request.model, tools,
            messages = new object[] { user, message, a, b }, tool_choice = "none", worker_count = 1 },
            preference: "respond-async");
        await JsonAsync(next, HttpStatusCode.Accepted);
        var path = Present(next.Headers.Location).OriginalString;
        using var poll = await ApiAsync(http, path);
        await JsonAsync(poll, HttpStatusCode.Accepted);
        using var cancel = await ApiAsync(http, path + "/cancel", new { });
        await JsonAsync(cancel);
        Console.WriteLine("PASS chat tools: schema, output guards, parallel calls, final-only SSE, SQL replay, scoped continuation, cancel.");
    }
}
