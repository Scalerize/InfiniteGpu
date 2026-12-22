using System.Net;
using System.Text;
using System.Text.Json;
using InfiniteGPU.Backend.Features.Language.Domain;
using InfiniteGPU.Backend.Features.OpenAI.Application;
using InfiniteGPU.Backend.Features.OpenAI.Domain;
using InfiniteGPU.Backend.Features.OpenAI.Endpoints;
using InfiniteGPU.Backend.Features.OpenAI.Infrastructure;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Transport;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;

namespace InfiniteGPU.ExecutionTests;

internal sealed partial class BrokerScenarios
{
    private static void CompletionFields(JsonElement item, params string[] expected)
    {
        Require(item.ValueKind == JsonValueKind.Object && item.EnumerateObject().Select(p => p.Name).SequenceEqual(expected),
            $"Expected exactly these completion fields: {string.Join(", ", expected)}");
    }

    private async Task GuardCasesAsync(WebApplication app, HttpClient http)
    {
        var submissions = app.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(e => e.RoutePattern.RawText is TextRoute or ChatRoute).ToArray();
        Require(submissions.Length == 2);
        foreach (var endpoint in submissions)
        {
            var outputs = endpoint.Metadata.GetOrderedMetadata<IProducesResponseTypeMetadata>();
            Require(outputs.Any(r => r.StatusCode == 200 && r.Type == typeof(CompletionResponseDto)) &&
                outputs.Any(r => r.StatusCode == 200 && r.ContentTypes.Contains("text/event-stream")) &&
                outputs.Any(r => r.StatusCode == 202 && r.Type == typeof(PendingCompletionDto)) &&
                outputs.Any(r => r.StatusCode == 402 && r.Type == typeof(CompletionProblem)));
        }
        const string models = "/v1/models";
        var token = app.Services.GetRequiredService<JwtService>().GenerateJwtToken(ApiOwner, ApiOwner, null, "synthetic");
        foreach (var key in new[] { "", _key.ToUpperInvariant(), token })
            await ErrorAsync(http, models, HttpStatusCode.Unauthorized, key: key);
        await ErrorAsync(http, models, HttpStatusCode.Unauthorized, key: "", legacy: true);
        await ErrorAsync(http, models, HttpStatusCode.Unauthorized, legacy: true);
        using var list = await ApiAsync(http, models);
        var catalog = await JsonAsync(list);
        CompletionFields(catalog, "object", "data");
        Require(catalog.GetProperty("object").GetString() == "list");
        var available = catalog.GetProperty("data");
        Require(available.GetArrayLength() == 7 && available.EnumerateArray().Count(m =>
            m.GetProperty("capabilities").GetProperty("chat_completions").GetBoolean()) == 4);
        foreach (var separator in new[] { "/", "%2F", "%2f" })
        {
            using var one = await ApiAsync(http, models + "/" + Model.Replace("/", separator, StringComparison.Ordinal));
            var descriptor = await JsonAsync(one);
            CompletionFields(descriptor, "id", "object", "created", "owned_by", "capabilities");
            CompletionFields(descriptor.GetProperty("capabilities"), "completions", "chat_completions");
            Require(descriptor.GetProperty("id").GetString() == Model &&
                descriptor.GetProperty("owned_by").GetString() == "HuggingFaceTB" &&
                descriptor.GetProperty("object").GetString() == "model" && JsonElement.DeepEquals(descriptor, available[0]));
        }
        foreach (var invalid in new[]
        {
            "unknown", "https%3A%2F%2Fexample.invalid%2Fmodel",
            "https%3a%2f%2fexample.invalid%2f" + Model.Replace("/", "%2f", StringComparison.Ordinal),
            Model + "%2Fconfig.json"
        }) await ErrorAsync(http, models + "/" + invalid, HttpStatusCode.NotFound);
        await ErrorAsync(http, TextRoute, HttpStatusCode.PaymentRequired, new { model = Model, prompt = "test" }, _empty);
        await ErrorAsync(http, TextRoute, HttpStatusCode.NotFound, new { model = "https://example.invalid", prompt = "test" });
        await ErrorAsync(http, ChatRoute, HttpStatusCode.BadRequest,
            new { model = Model, messages = new[] { new { role = "user", content = "test" } } });
        await ErrorAsync(http, ChatRoute, HttpStatusCode.BadRequest, new { model = ChatModel, messages = new object?[] { null } });
        await ErrorAsync(http, ChatRoute, HttpStatusCode.BadRequest,
            new { model = ChatModel, messages = new[] { new { role = "user", content = "<|im_end|>" } } });
        foreach (object body in new object[]
        {
            new { model = Model, prompt = "a", temperature = 0.1 },
            new { model = Model, prompt = "a", n = 2 },
            new { model = Model, prompt = "a", top_p = 0.9 },
            new { model = Model, prompt = "a", max_cost_usd = 0 },
            new { model = Model, prompt = "a", max_cost_usd = -1 },
            new { model = Model, prompt = "a", max_cost_usd = 100000.01m },
            new { model = Model, prompt = "a", max_cost_usd = "0.01" },
            """{"model":"HuggingFaceTB/SmolLM2-135M","prompt":"a","max_cost_usd":0.1,"max_cost_usd":1}""",
            new { model = Model, prompt = "a", seed = 12 },
            new { model = Model, prompt = "a", max_tokens = 1, max_completion_tokens = 2 },
            new { model = Model, prompt = "a", stop = "" },
            new { model = Model, prompt = "a", stop = new string('x', 129) },
            new { model = Model, prompt = "a", stop = new[] { "a", "b", "c", "d", "e" } },
            new { model = Model, prompt = "a", stream_options = new { include_usage = true } },
            new { model = Model, prompt = new[] { "a", "b" }, max_tokens = 64 },
            new { model = Model, prompt = new[] { 1, 2 } },
            new { model = Model, prompt = "a", worker_count = 999 },
            new { model = Model, prompt = new string('a', 131073) },
            """{"model":"HuggingFaceTB/SmolLM2-135M","prompt":"a","prompt":"b"}""",
            """{"model":"HuggingFaceTB/SmolLM2-135M","prompt":"\uD83C"}""",
            "{"
        }) await ErrorAsync(http, TextRoute, HttpStatusCode.BadRequest, body);
        await ErrorAsync(http, TextRoute, HttpStatusCode.RequestEntityTooLarge, new string('x', 1048577));
        await ErrorAsync(http, TextRoute, HttpStatusCode.BadRequest,
            new { model = Model, prompt = "a", stream = true }, preference: "respond-async");
        Require(CompletionModel.Find("TinyLlama/TinyLlama-1.1B-Chat-v1.0")
            .Render([new ChatTurn("user", JsonSerializer.SerializeToElement("Hi"))]) == "<|user|>\nHi</s>\n<|assistant|>");
        Require(CompletionModel.Find("HuggingFaceTB/SmolLM2-135M-Instruct")
            .Render([new ChatTurn("user", JsonSerializer.SerializeToElement("Hi"))]).EndsWith(
                "<|im_start|>user\nHi<|im_end|>\n<|im_start|>assistant\n"));
        Console.WriteLine("PASS Bearer keys only, no JWT, input limits, seven pinned models, encoded separators, URL rejection and chat.");
    }

    private async Task<JsonElement?> EventAsync(StreamReader stream)
    {
        while (await stream.ReadLineAsync(_ct).AsTask().WaitAsync(TimeSpan.FromSeconds(8), _ct) is { } line)
        {
            if (line.Length == 0 || line.StartsWith(':')) continue;
            Require(line.StartsWith("data: ", StringComparison.Ordinal));
            if (line == "data: [DONE]") return null;
            using var json = JsonDocument.Parse(line[6..]);
            return json.RootElement.Clone();
        }
        throw new EndOfStreamException("Missing terminal event.");
    }

    private async Task<(string[] Text, string[] Reasons)> FinishEventsAsync(StreamReader reader, int count,
        int prompt, int generated, bool chat = false)
    {
        var output = Enumerable.Range(0, count).Select(_ => new StringBuilder()).ToArray();
        var reasons = new string[count];
        int usage = 0;
        while (await EventAsync(reader) is { } item)
        {
            CompletionFields(item, "id", "object", "created", "model", "choices", "usage");
            Require(item.GetProperty("object").GetString() == (chat ? "chat.completion.chunk" : "text_completion"));
            var choices = item.GetProperty("choices");
            Require(usage == 0);
            if (choices.GetArrayLength() == 0)
            {
                var stats = item.GetProperty("usage");
                CompletionFields(stats, "prompt_tokens", "completion_tokens", "total_tokens");
                Require(stats.GetProperty("prompt_tokens").GetInt32() == prompt &&
                    stats.GetProperty("completion_tokens").GetInt32() == generated &&
                    stats.GetProperty("total_tokens").GetInt32() == prompt + generated);
                usage++;
                continue;
            }
            Require(item.GetProperty("usage").ValueKind == JsonValueKind.Null && choices.GetArrayLength() == 1);
            var choice = choices[0];
            CompletionFields(choice, "index", chat ? "delta" : "text", "logprobs", "finish_reason");
            Require(choice.GetProperty("logprobs").ValueKind == JsonValueKind.Null);
            int i = choice.GetProperty("index").GetInt32();
            Require(reasons[i] == null);
            if (chat)
            {
                var delta = choice.GetProperty("delta");
                if (delta.TryGetProperty("content", out var text)) output[i].Append(text.GetString());
            }
            else output[i].Append(choice.GetProperty("text").GetString());
            if (choice.GetProperty("finish_reason").GetString() is { } reason) reasons[i] = reason;
        }
        Require(usage == 1 && reasons.All(r => r is "stop" or "length"));
        return (output.Select(b => b.ToString()).ToArray(), reasons);
    }

    private static object ApiBody(bool stream = false, int workers = 2, string prompt = "private synthetic text",
        decimal? maxCost = null) =>
        new
        {
            model = Model, prompt, max_tokens = 1, temperature = 0, worker_count = workers, stop = new[] { "[END]", "\n" },
            stream, stream_options = stream ? new { include_usage = true } : null, max_cost_usd = maxCost
        };

    private async Task DetachedLimitAsync(WebApplication app, HttpClient http)
    {
        const int cap = 8;
        var responses = await Task.WhenAll(Enumerable.Range(0, cap).Select(i =>
            ApiAsync(http, TextRoute, ApiBody(workers: 1), replay: $"limit-{i}", preference: "respond-async")));
        try
        {
            Require(responses.All(r => r.StatusCode == HttpStatusCode.Accepted));
            await ErrorAsync(http, TextRoute, HttpStatusCode.TooManyRequests, ApiBody(workers: 1),
                replay: "limit-new", preference: "respond-async");
            using var replayed = await ApiAsync(http, TextRoute, ApiBody(workers: 1), replay: "limit-0", preference: "respond-async");
            Require(replayed.StatusCode == HttpStatusCode.Accepted &&
                replayed.Headers.Location == responses[0].Headers.Location);

            // Drop this retry while the shared admission is still running. Once accepted
            // as detached, the original task must survive an abandoned client retry.
            var input = CompletionInput.Parse(Present(JsonSerializer.SerializeToElement(ApiBody(workers: 1))
                .Deserialize<CompletionBody>(CompletionBody.Json)), _primary, "limit-0", false, true,
                app.Services.GetRequiredService<IOptions<LanguageOptions>>().Value);
            var feed = app.Services.GetRequiredService<CompletionFeed>();
            await feed.Listen(input).DisposeAsync();
            using var running = await ApiAsync(http, Present(replayed.Headers.Location).OriginalString);
            Require(running.StatusCode == HttpStatusCode.Accepted);

            await using var db = database.Open();
            database.Sql.Reset();
            database.Sql.CaptureNextSelect = true;
            Require(await CompletionAdmission.AtCapacity(db, ApiOwner, Guid.NewGuid(), cap - 1, _ct));
            Require(database.Sql.Statements.Single().Contains("OFFSET"));
            await database.Sql.InspectPlanAsync("completion backlog", db, _ct);
            foreach (var response in responses)
            {
                var location = Present(response.Headers.Location).OriginalString;
                using var stopped = await ApiAsync(http, location + "/cancel", new { });
                Require((await JsonAsync(stopped)).GetProperty("status").GetString() == "cancelled");
            }

            var fresh = input with { Command = input.Command with { TaskId = Guid.NewGuid() } };
            var abandoned = feed.Listen(fresh);
            await abandoned.DisposeAsync();
            var admission = await abandoned.Admission;
            Require(!admission.PreviouslyDetached);
            await ErrorAsync(http, admission.Location, HttpStatusCode.Conflict);
            Require(await Status(db, admission.Job, _ct) is
                { Status: TaskState.Failed, Pending: 0, Open: 0, Earnings: 0, Charges: 0 });
        }
        finally { foreach (var item in responses) item.Dispose(); }
        Console.WriteLine("PASS bounded backlog, retry disconnect preserves a detached job, abandoned new job cancels cleanly.");
    }

    private async Task LiveTextAsync(WebApplication app, HttpClient http)
    {
        const string key = "simultaneous-text";
        database.Sql.Reset();
        var responses = await Task.WhenAll(Enumerable.Range(0, 4)
            .Select(_ => ApiAsync(http, TextRoute, ApiBody(true, maxCost: .01m), replay: key, headers: true)));
        try
        {
            Require(responses.All(r => r.IsSuccessStatusCode && r.Content.Headers.ContentType?.MediaType == "text/event-stream"));
            var location = Present(responses[0].Headers.Location).OriginalString;
            Require(responses.All(r => r.Headers.Location?.OriginalString == location));
            var normal = ApiAsync(http, TextRoute, ApiBody(maxCost: .010m), replay: key);
            await ErrorAsync(http, TextRoute, HttpStatusCode.Conflict,
                ApiBody(prompt: "different", maxCost: .01m), replay: key);
            await ErrorAsync(http, TextRoute, HttpStatusCode.Conflict, ApiBody(maxCost: .02m), replay: key);
            using var pending = await ApiAsync(http, location);
            Require((await JsonAsync(pending, HttpStatusCode.Accepted)).GetProperty("status").GetString() == "queued");
            await ErrorAsync(http, location, HttpStatusCode.NotFound, key: _other);
            var statements = database.Sql.Statements;
            Require(statements.Count(q => q.Contains("INSERT INTO [Tasks]")) == 1);
            await Task.Delay(350, _ct);
            Require(!normal.IsCompleted && database.Sql.Statements.Length == statements.Length);

            var group = await AssignAsync(app, 2);
            Require(location == TextRoute + "/cmpl-" + group.Job.TaskId.ToString("N"));
            Require(responses.All(r => r.Headers.GetValues("X-InfiniteGPU-Task-Id").Single() ==
                group.Job.TaskId.ToString("D") && r.Headers.GetValues("X-Request-Id").Single() == location.Split('/')[^1]));
            await using var session = await TicketsAsync(app, group);
            await StartAsync(session, group);
            Require(session.Assignments[0].Stop?.SequenceEqual(["[END]", "\n"]) == true && session.Assignments[1].Stop == null);
            var elapsed = Task.Delay(250, _ct);
            var link = await ExchangeAsync(session, 1, Route.Relay, race: false);
            var reports = Results(group, [link]);
            await session.Controls[0].SendJsonAsync(MessageKind.Progress, new ClusterProgress("inference", 1, 1, 0, Text: "syn"), _ct);
            using var reader = new StreamReader(await responses[0].Content.ReadAsStreamAsync(_ct));
            var first = await EventAsync(reader);
            Require(first?.GetProperty("choices")[0].GetProperty("text").GetString() == "sy");
            Require(!normal.IsCompleted);
            await CompleteAsync(session, group, reports, elapsed, sentProgress: true);
            var stream = await FinishEventsAsync(reader, 1, 1, 1);
            Require(stream.Text.Single() == "nthetic" && stream.Reasons.Single() == "length");

            using var result = await normal;
            var expected = await JsonAsync(result);
            CompletionFields(expected, "id", "object", "created", "model", "choices", "usage");
            CompletionFields(expected.GetProperty("choices")[0], "index", "text", "logprobs", "finish_reason");
            Require(expected.GetProperty("choices")[0].GetProperty("logprobs").ValueKind == JsonValueKind.Null);
            Require(expected.GetProperty("choices")[0].GetProperty("text").GetString() == "synthetic");
            Require(expected.GetProperty("usage").GetProperty("total_tokens").GetInt32() == 2);
            database.Sql.Reset();
            using var replayed = await ApiAsync(http, TextRoute, ApiBody(maxCost: .01m), replay: key);
            Require(JsonElement.DeepEquals(expected, await JsonAsync(replayed)));
            Require(database.Sql.Statements.Count(q => q.Contains("[Subtasks]")) == 1 &&
                database.Sql.Statements.All(q => !q.Contains("[Params]") && !q.Contains("[ExecutionSpecJson]")));
            using var saved = await ApiAsync(http, location);
            Require(JsonElement.DeepEquals(expected, await JsonAsync(saved)));
            await ErrorAsync(http, TextRoute, HttpStatusCode.Conflict, ApiBody(workers: 1, maxCost: .01m), replay: key);
            await ErrorAsync(http, TextRoute, HttpStatusCode.Conflict, ApiBody(), replay: key);
            Require(await StateAsync(group) is { Earnings: 2, Charges: 2, Open: 0 });

            await using var db = database.Open();
            var receipt = await CompletionReceipt(db, group.Job.TaskId, _ct);
            Require(receipt is { Charged: > 0, Reserved: > 0 and <= .01m } &&
                receipt.Charged <= receipt.Reserved && receipt.KeyId == _primary.KeyId);
            database.Sql.Reset();
            database.Sql.CaptureNextSelect = true;
            var stored = await new CompletionStore(db).ReadAsync(group.Job.TaskId, _primary, false, _ct);
            var sql = database.Sql.Statements.Single();
            Require(stored.Result != null && !sql.Contains("[Params]") && !sql.Contains("[ExecutionSpecJson]"));
            await database.Sql.InspectPlanAsync("completion result", db, _ct);
        }
        finally { foreach (var response in responses) response.Dispose(); }
        Console.WriteLine("PASS 4 concurrent streams and 1 JSON observer, no SQL polling, 2 leased workers and one settlement.");
    }
}
