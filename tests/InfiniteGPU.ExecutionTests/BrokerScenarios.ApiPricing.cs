using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using InfiniteGPU.Backend.Features.Language.Domain;
using InfiniteGPU.Backend.Features.OpenAI.Domain;
using InfiniteGPU.Backend.Features.OpenAI.Infrastructure;
using InfiniteGPU.Backend.Features.Pricing.Domain;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Transport;
using Microsoft.AspNetCore.Builder;

namespace InfiniteGPU.ExecutionTests;

internal sealed partial class BrokerScenarios
{
    private sealed record Receipt(Guid? KeyId, decimal Reserved, decimal? Charged, bool Synthetic, bool Priced);
    private static readonly Func<AppDbContext, Guid, CancellationToken, Task<Receipt?>> CompletionReceipt =
        EF.CompileAsyncQuery((AppDbContext db, Guid job, CancellationToken ct) =>
            db.Tasks.AsNoTracking().Where(t => t.Id == job && t.UserId == ApiOwner)
                .Select(t => new Receipt(t.BillingKeyId, t.EstimatedCost, t.ChargedUsd, t.Synthetic, t.PricingJson != null))
                .SingleOrDefault());

    private static object CappedChat(decimal? maximum, bool stream = false) => new
    {
        model = ChatModel, messages = new[]
        {
            new { role = "system", content = "Be concise." }, new { role = "user", content = "Hi" }
        },
        worker_count = 1, max_completion_tokens = 1, stream, max_cost_usd = maximum
    };

    private async Task CompletionPricingAsync(WebApplication app, HttpClient http)
    {
        const string detached = "respond-async";
        const string replay = "same-client-id";
        var exact = new RateCard().Tokens(128, 1, 1).Maximum;
        await using var db = database.Open();
        var now = database.Clock.GetUtcNow().UtcDateTime;
        Entity.ApiKey CreateKey(bool restricted)
        {
            var key = "test-" + Guid.NewGuid().ToString("N");
            return new Entity.ApiKey
            {
                UserId = ApiOwner, Key = key, Prefix = key[..16], CreatedAtUtc = now, TemplatesOnly = restricted,
                MonthlyLimitUsd = exact, Synthetic = true
            };
        }
        var sibling = CreateKey(false);
        var restricted = CreateKey(true);
        db.ApiKeys.AddRange(sibling, restricted);
        await db.SaveChangesAsync(_ct);

        // A cap below the quote must be rejected before starting a stream or writing a hold.
        database.Sql.Reset();
        foreach (var route in new[] { TextRoute, ChatRoute })
        foreach (var mode in new[] { "sync", "stream", detached })
        {
            var stream = mode == "stream";
            var cap = exact - .000000000001m;
            var body = route == ChatRoute ? CappedChat(cap, stream) : ApiBody(stream, 1, maxCost: cap);
            using var refused = await ApiAsync(http, route, body, replay: replay, headers: true,
                preference: mode == detached ? detached : null);
            Require(refused.Headers.Location == null && refused.Content.Headers.ContentType?.MediaType == "application/json");
            var error = (await JsonAsync(refused, HttpStatusCode.PaymentRequired)).GetProperty("error");
            Require(error.GetProperty("message").GetString()?.Contains("max_cost_usd") == true);
        }
        Require(!database.Sql.Statements.Any(s => s.Contains("INSERT INTO [Tasks]")));

        // One key, one operation, one reservation. The same client ID is independent elsewhere.
        var text = ApiBody(workers: 1, maxCost: exact);
        using var ownerText = await ApiAsync(http, TextRoute, text, replay: replay, preference: detached);
        // The entire monthly budget fits exactly one hold, even when two HTTP callers race.
        var first = ApiAsync(http, TextRoute, text, sibling.Key, replay, detached);
        var retry = ApiAsync(http, TextRoute, text, sibling.Key, replay, detached);
        using var siblingText = await first;
        using var concurrent = await retry;
        Require(concurrent.StatusCode == HttpStatusCode.Accepted && concurrent.Headers.Location == siblingText.Headers.Location);
        using var ownerChat = await ApiAsync(http, ChatRoute, CappedChat(exact), replay: replay, preference: detached);
        var responses = new[] { ownerText, siblingText, ownerChat };
        Require(responses.All(r => r.StatusCode == HttpStatusCode.Accepted),
            $"Expected three accepted submissions, got {string.Join(", ", responses.Select(r => r.StatusCode))}.");
        Require(responses.Select(r => r.Headers.GetValues("X-InfiniteGPU-Task-Id").Single()).Distinct().Count() == 3);
        Require(database.Sql.Statements.Count(s => s.Contains("INSERT INTO [Tasks]")) == 3);
        foreach (var accepted in responses)
        {
            var isSibling = accepted == siblingText;
            var path = Present(accepted.Headers.Location).OriginalString;
            var otherKey = isSibling ? _key : sibling.Key;
            var job = Guid.Parse(accepted.Headers.GetValues("X-InfiniteGPU-Task-Id").Single());
            var hold = Present(await CompletionReceipt(db, job, _ct));
            Require(hold.KeyId == (isSibling ? sibling.Id : _primary.KeyId) && hold.Synthetic == isSibling &&
                hold.Priced && hold.Charged == null && hold.Reserved == exact);
            await ErrorAsync(http, path, HttpStatusCode.NotFound, key: otherKey);
            await ErrorAsync(http, path + "/cancel", HttpStatusCode.NotFound, new { }, otherKey);
            await ErrorAsync(http, path, HttpStatusCode.Forbidden, key: restricted.Key);
            await ErrorAsync(http, path + "/cancel", HttpStatusCode.Forbidden, new { }, restricted.Key);
        }
        await ErrorAsync(http, "/v1/models", HttpStatusCode.Forbidden, key: restricted.Key);
        await ErrorAsync(http, TextRoute, HttpStatusCode.Forbidden, text, restricted.Key, replay, detached);
        await ErrorAsync(http, ChatRoute, HttpStatusCode.Forbidden, CappedChat(exact, true), restricted.Key, replay);
        await ErrorAsync(http, ChatRoute, HttpStatusCode.Conflict, CappedChat(.01m), replay: replay, preference: detached);
        await ErrorAsync(http, TextRoute, HttpStatusCode.Conflict, ApiBody(workers: 1), replay: replay, preference: detached);
        using var existing = await ApiAsync(http, TextRoute, text, sibling.Key, replay, detached);
        Require(existing.StatusCode == HttpStatusCode.Accepted && existing.Headers.Location == siblingText.Headers.Location);
        await ErrorAsync(http, TextRoute, HttpStatusCode.TooManyRequests, text, sibling.Key, "second", detached);
        foreach (var response in responses)
        {
            var path = Present(response.Headers.Location).OriginalString;
            var key = response == siblingText ? sibling.Key : _key;
            using var cancelled = await ApiAsync(http, path + "/cancel", new { }, key);
            Require((await JsonAsync(cancelled)).GetProperty("status").GetString() == "cancelled");
            await ErrorAsync(http, path, HttpStatusCode.Conflict, key: key);
        }
        using var released = await ApiAsync(http, TextRoute, text, sibling.Key, "second", detached);
        Require(released.StatusCode == HttpStatusCode.Accepted);
        using var stop = await ApiAsync(http, Present(released.Headers.Location).OriginalString + "/cancel", new { }, sibling.Key);
        Require(stop.StatusCode == HttpStatusCode.OK);
        Console.WriteLine("PASS caps for chat and text in all transports, key and route isolation, monthly budget, GET and cancellation.");

        await HistoricalCompletionsAsync(app, http, sibling.Key, restricted.Key);
        await RestrictedDuringStreamAsync(app, http, sibling);
        Require(await db.ApiKeys.Where(a => a.Id == sibling.Id || a.Id == restricted.Id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(a => a.IsActive, false), _ct) == 2);
    }

    private async Task HistoricalCompletionsAsync(WebApplication app, HttpClient http, string newerKey, string restricted)
    {
        const string replay = "v1-before-key-scoping";
        const string pending = "v1-historical-chat";
        const string result = "Saved output";
        const decimal oldEstimate = .12m;
        await using var db = database.Open();
        var limits = app.Services.GetRequiredService<IOptions<LanguageOptions>>().Value;
        var created = database.Clock.GetUtcNow().UtcDateTime.AddSeconds(-10);
        var usage = new GenerationUsage(1, [1], ["length"], [1], [null]);
        var receipt = JsonSerializer.Serialize(new { usage }, JsonSerializerOptions.Web);
        var outputs = JsonSerializer.Serialize(new
        {
            outputs = new[] { new { tensorName = "text", payload = result }, new { tensorName = "stage", payload = receipt } }
        });

        // Build fixtures using the old owner-only ID and v1 digest independently from the new lookup.
        Guid SeedHistorical(string key, object body, bool chat)
        {
            var id = new Guid(SHA256.HashData(
                JsonSerializer.SerializeToUtf8Bytes(new[] { "InfiniteGPU/v1", ApiOwner, key })).AsSpan(0, 16));
            var request = CompletionInput.Parse(Present(JsonSerializer.SerializeToElement(body)
                .Deserialize<CompletionBody>(CompletionBody.Json)), _primary, null, chat, chat, limits).Command;
            var digest = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
            {
                version = 1, chat, detached = chat, request.Model, request.Prompt, request.JsonLines, request.WorkerCount,
                request.MaxNewTokens, request.Stop
            })));
            db.Tasks.Add(new Entity.Task
            {
                Id = id, UserId = ApiOwner, Type = TaskType.Inference, CreatedAt = created,
                Name = request.Name, EstimatedCost = oldEstimate, SubmissionSha256 = digest,
                Status = chat ? TaskState.Pending : TaskState.Completed,
                Subtasks = [new Entity.Subtask
                {
                    TaskId = id, CreatedAt = created, Cooperative = true, ShardIndex = 0, ShardCount = 1,
                    Status = chat ? SubtaskStatus.Pending : SubtaskStatus.Completed, ResultsJson = chat ? null : outputs
                }]
            });
            return id;
        }

        var text = ApiBody(workers: 1);
        var oldId = SeedHistorical(replay, text, false);
        var chat = CappedChat(null);
        var oldChatId = SeedHistorical(pending, chat, true);
        await db.SaveChangesAsync(_ct);
        var location = TextRoute + "/cmpl-" + oldId.ToString("N");
        var chatLocation = ChatRoute + "/chatcmpl-" + oldChatId.ToString("N");
        var input = CompletionInput.Parse(Present(JsonSerializer.SerializeToElement(text)
            .Deserialize<CompletionBody>(CompletionBody.Json)), _primary, replay, false, false, limits);
        database.Sql.Reset();
        database.Sql.CaptureNextSelect = true;
        var resolved = await new CompletionStore(db).ResolveReplayAsync(input, _ct);
        Require(resolved.Id == oldId && input.Id != oldId && resolved.Replay is { Terminal: true });
        var lookup = database.Sql.Statements.Single();
        Require(lookup.Contains("[BillingKeyId]") && !lookup.Contains("[Subtasks]") && !lookup.Contains("[ResultData]"));
        await database.Sql.InspectPlanAsync("historical completion lookup", db, _ct);

        database.Sql.Reset();
        using var prior = await ApiAsync(http, location);
        var stored = await JsonAsync(prior);
        Require(stored.GetProperty("choices")[0].GetProperty("text").GetString() == result);
        using var same = await ApiAsync(http, TextRoute, text, replay: replay);
        Require(same.Headers.Location?.OriginalString == location && JsonElement.DeepEquals(stored, await JsonAsync(same)));
        using var stream = await ApiAsync(http, TextRoute, ApiBody(true, 1), replay: replay, headers: true);
        Require(stream.Headers.Location?.OriginalString == location && stream.Content.Headers.ContentType?.MediaType == "text/event-stream");
        using var reader = new StreamReader(await stream.Content.ReadAsStreamAsync(_ct));
        Require((await FinishEventsAsync(reader, 1, 1, 1)).Text.Single() == result);
        await ErrorAsync(http, TextRoute, HttpStatusCode.Conflict, ApiBody(workers: 1, maxCost: .2m), replay: replay);
        await ErrorAsync(http, TextRoute, HttpStatusCode.Conflict, ApiBody(workers: 1, prompt: "different"), replay: replay);
        await ErrorAsync(http, location, HttpStatusCode.NotFound, key: newerKey);
        await ErrorAsync(http, location, HttpStatusCode.Forbidden, key: restricted);
        await ErrorAsync(http, location, HttpStatusCode.NotFound, key: _other);
        await ErrorAsync(http, chatLocation + "/cancel", HttpStatusCode.NotFound, new { }, newerKey);
        using var queued = await ApiAsync(http, ChatRoute, chat, replay: pending, preference: "respond-async");
        Require(queued.StatusCode == HttpStatusCode.Accepted && queued.Headers.Location?.OriginalString == chatLocation);
        Require(!database.Sql.Statements.Any(s => s.Contains("INSERT INTO [Tasks]")));
        Require(await CompletionReceipt(db, oldId, _ct) is
            { KeyId: null, Priced: false, Charged: null, Reserved: oldEstimate });
        using var cancel = await ApiAsync(http, chatLocation + "/cancel", new { });
        var cancelled = await JsonAsync(cancel);
        CompletionFields(cancelled, "id", "object", "status");
        Require(cancelled.GetProperty("status").GetString() == "cancelled" &&
            cancelled.GetProperty("object").GetString() == "infinitegpu.job");
        await ErrorAsync(http, ChatRoute, HttpStatusCode.Conflict, chat, replay: pending, preference: "respond-async");
        Console.WriteLine("PASS historical IDs, one scoped replay lookup, saved SSE and JSON, original bill, pending chat and cancellation.");
    }

    private async Task RestrictedDuringStreamAsync(WebApplication app, HttpClient http, Entity.ApiKey key)
    {
        using var waiting = await ApiAsync(http, TextRoute, ApiBody(true, 1), key.Key, "now-restricted", headers: true);
        Require(waiting.StatusCode == HttpStatusCode.OK);
        var group = await AssignAsync(app, 1);
        await using var session = await TicketsAsync(app, group);
        await StartAsync(session, group);
        await using var db = database.Open();
        Require(await db.ApiKeys.Where(a => a.Id == key.Id && a.IsActive)
            .ExecuteUpdateAsync(setters => setters.SetProperty(a => a.TemplatesOnly, true), _ct) == 1);
        await session.Controls[0].SendJsonAsync(MessageKind.Progress,
            new ClusterProgress("inference", 1, 1, 0, Text: "never visible"), _ct);
        using var reader = new StreamReader(await waiting.Content.ReadAsStreamAsync(_ct));
        var error = await EventAsync(reader);
        if (error is { } failed) CompletionFields(failed.GetProperty("error"), "message", "type", "param", "code");
        Require(error?.GetProperty("error").GetProperty("code").GetString() == "permission_denied");
        Require(await EventAsync(reader) == null);
        Require(await StateAsync(group) is { Status: TaskState.Failed, Earnings: 0, Charges: 0, Open: 0 });
        Console.WriteLine("PASS template-only restriction during startup suppresses the first SSE prefix and ends the stream.");
    }
}
