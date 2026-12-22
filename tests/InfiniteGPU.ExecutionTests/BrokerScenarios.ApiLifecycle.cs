using System.Net;
using System.Text.Json;
using InfiniteGPU.Backend.Features.Language.Domain;
using InfiniteGPU.Backend.Features.OpenAI.Application;
using InfiniteGPU.Backend.Features.OpenAI.Domain;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Transport;
using Microsoft.AspNetCore.Builder;

namespace InfiniteGPU.ExecutionTests;

internal sealed partial class BrokerScenarios
{
    private async Task ChatAndBatchAsync(WebApplication app, HttpClient http)
    {
        var chat = new
        {
            model = ChatModel, messages = new object[]
            {
                new { role = "system", content = "Be concise." },
                new { role = "user", content = new[] { new { type = "text", text = "Hi" } } }
            },
            max_completion_tokens = 3, stop = "\n", stream = true, worker_count = 1, max_cost_usd = .01m,
            stream_options = new { include_usage = true }
        };
        using var response = await ApiAsync(http, ChatRoute, chat, replay: "chat", headers: true);
        Require(response.StatusCode == HttpStatusCode.OK);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(_ct));
        var first = await EventAsync(reader);
        Require(first?.GetProperty("choices")[0].GetProperty("delta").GetProperty("role").GetString() == "assistant");
        var group = await AssignAsync(app, 1);
        await using var session = await TicketsAsync(app, group);
        const string expected = "<|im_start|>system\nBe concise.<|im_end|>\n<|im_start|>user\nHi<|im_end|>\n<|im_start|>assistant\n";
        await ConnectAsync(session, group, expectedPrompt: expected);
        await BeginAsync(session, group);
        var elapsed = Task.Delay(250, _ct);
        await session.Controls[0].SendJsonAsync(MessageKind.Progress, new ClusterProgress("inference", 2, 3, 0, Text: "Hé"), _ct);
        var report = Results(group, [])[0] with
        {
            Calls = 3, TokenCount = 2, Text = "Héllo ✅", Usage = new GenerationUsage(1, [2], ["stop"], [1], [null])
        };
        await CompleteAsync(session, group, [report], elapsed, sentProgress: true);
        var data = await FinishEventsAsync(reader, 1, 1, 2, chat: true);
        Require(data.Text.Single() == report.Text && data.Reasons.Single() == "stop");
        using var stored = await ApiAsync(http, Present(response.Headers.Location).OriginalString);
        var saved = await JsonAsync(stored);
        CompletionFields(saved, "id", "object", "created", "model", "choices", "usage");
        CompletionFields(saved.GetProperty("choices")[0], "index", "message", "logprobs", "finish_reason");
        CompletionFields(saved.GetProperty("choices")[0].GetProperty("message"), "role", "content");
        Require(saved.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() == report.Text);
        using var direct = await ApiAsync(http, ChatRoute, new
        {
            chat.model, chat.messages, chat.max_completion_tokens, chat.stop, chat.worker_count, max_cost_usd = .010m
        }, replay: "chat");
        Require(direct.Headers.Location == response.Headers.Location && JsonElement.DeepEquals(saved, await JsonAsync(direct)));
        // Replay the same completed answer without usage. The opening, content and terminal chat deltas
        // have different shapes and must not grow nullable fields when the response DTO changes.
        using var replayed = await ApiAsync(http, ChatRoute, new
        {
            chat.model, chat.messages, chat.max_completion_tokens, chat.stop, chat.worker_count, chat.max_cost_usd, chat.stream
        }, replay: "chat", headers: true);
        Require(replayed.Headers.Location == response.Headers.Location &&
            replayed.Content.Headers.ContentType?.MediaType == "text/event-stream");
        using var replayReader = new StreamReader(await replayed.Content.ReadAsStreamAsync(_ct));
        for (int i = 0; i < 3; i++)
        {
            var item = await EventAsync(replayReader) ?? throw new EndOfStreamException("Missing chat delta.");
            CompletionFields(item, "id", "object", "created", "model", "choices");
            var choice = item.GetProperty("choices")[0];
            CompletionFields(choice, "index", "delta", "logprobs", "finish_reason");
            Require(choice.GetProperty("logprobs").ValueKind == JsonValueKind.Null &&
                choice.GetProperty("finish_reason").GetString() == (i == 2 ? "stop" : null));
            var delta = choice.GetProperty("delta");
            if (i == 2)
            {
                CompletionFields(delta);
                continue;
            }
            if (i == 0) CompletionFields(delta, "role", "content");
            else CompletionFields(delta, "content");
            Require(delta.GetProperty("content").GetString() == (i == 0 ? "" : report.Text));
        }
        Require(await EventAsync(replayReader) == null);
        await ErrorAsync(http, TextRoute + "/cmpl-" + group.Job.TaskId.ToString("N"), HttpStatusCode.NotFound);

        foreach (bool live in new[] { false, true })
        {
            var batch = new
            {
                model = Model, prompt = new[] { "a", "b", "c" }, max_tokens = 1, worker_count = 1, stream = live,
                max_cost_usd = .01m,
                stop = new[] { "AB", "\n", "🛑" },
                stream_options = live ? new { include_usage = true } : null
            };
            using var batchResponse = await ApiAsync(http, TextRoute, batch, replay: "batch-" + live,
                preference: live ? null : "respond-async", headers: true);
            if (!live)
            {
                var job = await JsonAsync(batchResponse, HttpStatusCode.Accepted);
                CompletionFields(job, "id", "object", "created", "model", "status");
                Require(batchResponse.Headers.RetryAfter?.Delta == TimeSpan.FromSeconds(3) &&
                    batchResponse.Headers.GetValues("Location").Count() == 1);
                Require(job.GetProperty("object").GetString() == "infinitegpu.job");
            }
            else Require(batchResponse.IsSuccessStatusCode);
            var active = await AssignAsync(app, 1);
            await using var worker = await TicketsAsync(app, active);
            await ConnectAsync(worker, active, expectedPrompt: "\"a\"\n\"b\"\n\"c\"");
            await BeginAsync(worker, active);
            Require(active.Job is { JsonLines: true, SequenceCount: 3 });
            var processing = Task.Delay(250, _ct);
            await worker.Controls[0].SendJsonAsync(MessageKind.Progress, new ClusterProgress("inference", 3, 3, 0), _ct);
            string[] outputs = ["A", "B", "🎉"];
            var receipt = Results(active, [])[0] with
            {
                Calls = 6, TokenCount = 3, Text = JsonSerializer.Serialize(outputs),
                Usage = new GenerationUsage(3, [1, 1, 1], ["length", "length", "length"], [1, 1, 1], [null, null, null])
            };
            var member = new ReservedMember(ApiOwner, active.Leases[0], worker.Assignments[0], 16L << 30,
                database.Clock.GetUtcNow().UtcDateTime, null);
            var ready = new WorkerReady(1, 0, 1, 1, 1, 0, 3);
            foreach (var marker in Present(member.Assignment.Stop))
            {
                for (int i = 0; i < outputs.Length; ++i)
                {
                    var invalid = (string[])outputs.Clone();
                    invalid[i] += marker;
                    try { RunReports.Check(member, ready, receipt with { Text = JsonSerializer.Serialize(invalid) }, 3, 1); }
                    catch (InvalidDataException) { continue; }
                    throw new InvalidOperationException("Accepted a stop marker in a batch element.");
                }
            }
            await CompleteAsync(worker, active, [receipt], processing, sentProgress: true);
            if (live)
            {
                using var stream = new StreamReader(await batchResponse.Content.ReadAsStreamAsync(_ct));
                var finish = await FinishEventsAsync(stream, 3, 3, 3);
                Require(finish.Text.SequenceEqual(outputs));
            }
            using var read = await ApiAsync(http, Present(batchResponse.Headers.Location).OriginalString);
            var choices = (await JsonAsync(read)).GetProperty("choices");
            Require(choices.EnumerateArray().Select(c => c.GetProperty("text").GetString()).SequenceEqual(outputs));
        }
        Console.WriteLine("PASS chat deltas, Unicode, stop, both token limits, JSONL streamed and asynchronous retrieval.");
    }

    private async Task InterruptionsAsync(WebApplication app, HttpClient http)
    {
        using var timed = await ApiAsync(http, TextRoute, ApiBody(workers: 1), replay: "wait", preference: "wait=1");
        await JsonAsync(timed, HttpStatusCode.GatewayTimeout);
        await ErrorAsync(http, Present(timed.Headers.Location).OriginalString, HttpStatusCode.Conflict);

        var wake = app.Services.GetRequiredService<DispatchWakeup>();
        while (await wake.WaitAsync(TimeSpan.FromMilliseconds(10), _ct)) { }
        using var abort = CancellationTokenSource.CreateLinkedTokenSource(_ct);
        var gone = ApiAsync(http, TextRoute, ApiBody(workers: 1), replay: "disconnected", token: abort.Token);
        Require(await wake.WaitAsync(TimeSpan.FromSeconds(8), _ct));
        await abort.CancelAsync();
        await ThrowsAsync<OperationCanceledException>(async () => { using var unused = await gone; });
        Require(await wake.WaitAsync(TimeSpan.FromSeconds(8), _ct));
        await ErrorAsync(http, TextRoute, HttpStatusCode.Conflict, ApiBody(workers: 1), replay: "disconnected");

        using var keeper = await ApiAsync(http, TextRoute, ApiBody(true, 1), replay: "partial", headers: true);
        Require(keeper.IsSuccessStatusCode);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(_ct);
        var duplicate = ApiAsync(http, TextRoute, ApiBody(workers: 1), replay: "partial", token: cancel.Token);
        await Task.Delay(200, _ct);
        await cancel.CancelAsync();
        await ThrowsAsync<OperationCanceledException>(async () => { using var unused = await duplicate; });
        using var pending = await ApiAsync(http, Present(keeper.Headers.Location).OriginalString);
        await JsonAsync(pending, HttpStatusCode.Accepted);
        var group = await AssignAsync(app, 1);
        await using var session = await TicketsAsync(app, group);
        await StartAsync(session, group);
        using var reader = new StreamReader(await keeper.Content.ReadAsStreamAsync(_ct));
        await session.Controls[0].SendJsonAsync(MessageKind.Progress, new ClusterProgress("inference", 1, 1, 0, Text: "partial"), _ct);
        var part = await EventAsync(reader);
        Require(part?.GetProperty("choices")[0].GetProperty("text").GetString() == "partia");
        await using var scope = app.Services.CreateAsyncScope();
        var scheduler = scope.ServiceProvider.GetRequiredService<TaskAssignmentService>();
        var lost = await scheduler.FailSubtaskAsync(group.Leases[0], _ct);
        Require(lost is { WasReassigned: false, TaskFailed: true });
        var error = await EventAsync(reader);
        Require(error?.GetProperty("error").GetProperty("code").GetString() == "stream_interrupted");
        Require(await EventAsync(reader) == null);
        Require(await StateAsync(group) is { Status: TaskState.Failed, Earnings: 0, Charges: 0, Open: 0 });
        Console.WriteLine("PASS HTTP deadline, abandoned request, remaining subscriber, partial stream fails without contradictory output.");
    }

    private async Task BeforeOutputAsync(WebApplication app, HttpClient http)
    {
        using var waiting = await ApiAsync(http, TextRoute, ApiBody(true, 1), replay: "retry-before", headers: true);
        Require(waiting.IsSuccessStatusCode);
        using var reader = new StreamReader(await waiting.Content.ReadAsStreamAsync(_ct));
        var first = await AssignAsync(app, 1);
        await using var lost = await TicketsAsync(app, first);
        await StartAsync(lost, first);
        await using var scope = app.Services.CreateAsyncScope();
        var scheduler = scope.ServiceProvider.GetRequiredService<TaskAssignmentService>();
        Require(await scheduler.FailSubtaskAsync(first.Leases[0], _ct) is { WasReassigned: true, TaskFailed: false });
        var feed = app.Services.GetRequiredService<CompletionFeed>();
        feed.Report(first.Job.TaskId, ApiOwner, first.Leases[0].LeaseId, "stale before retry");
        database.Clock.Advance(database.Options.Value.SweepSeconds + 1);
        var second = await AssignAsync(app, 1);
        Require(second.Job.TaskId == first.Job.TaskId && first.Leases[0].LeaseId != second.Leases[0].LeaseId);
        _previousAttempts.Add(first.Job.TaskId, first.Leases);
        await using var ready = await TicketsAsync(app, second);
        await StartAsync(ready, second);
        feed.Report(first.Job.TaskId, ApiOwner, first.Leases[0].LeaseId, "stale in new room");
        await CompleteAsync(ready, second, Results(second, []), Task.Delay(250, _ct));
        var answer = await FinishEventsAsync(reader, 1, 1, 1);
        Require(answer.Text.Single() == "synthetic");
        Console.WriteLine("PASS retry before visible output with a new lease, old progress cannot leak into the SSE stream.");
    }

    private async Task AfterOutputAsync(WebApplication app, HttpClient http)
    {
        foreach (var action in new[] { "finish", "cancel", "expire" })
        {
            string key = "delivered-" + action;
            using var response = await ApiAsync(http, TextRoute, ApiBody(true, 1), replay: key, headers: true);
            Require(response.IsSuccessStatusCode);
            var location = Present(response.Headers.Location).OriginalString;
            var group = await AssignAsync(app, 1);
            await using var session = await TicketsAsync(app, group);
            await StartAsync(session, group);
            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(_ct));
            const string generated = "syn🎉";
            await session.Controls[0].SendJsonAsync(MessageKind.Progress,
                new ClusterProgress("inference", 1, 1, 0, Text: generated), _ct);
            var chunk = await EventAsync(reader);
            Require(chunk?.GetProperty("choices")[0].GetProperty("text").GetString() == "syn");
            await ErrorAsync(http, location + "/cancel", HttpStatusCode.NotFound, new { }, key: _other);
            if (action == "cancel")
            {
                using var stopped = await ApiAsync(http, location + "/cancel", new { });
                Require((await JsonAsync(stopped)).GetProperty("status").GetString() == "cancelled");
                var error = await EventAsync(reader);
                Require(error?.GetProperty("error").GetProperty("code").GetString() == "stream_interrupted");
                Require(await EventAsync(reader) == null);
            }
            else
            {
                reader.Dispose();
                response.Dispose();
                await Task.Delay(350, _ct);
                Require(await StateAsync(group) is { Status: TaskState.InProgress, Open: 1, Charges: 0 });
                if (action == "finish")
                {
                    var report = Results(group, [])[0] with { Text = generated };
                    await CompleteAsync(session, group, [report], Task.Delay(250, _ct), sentProgress: true);
                    using var saved = await ApiAsync(http, location);
                    var result = await JsonAsync(saved);
                    Require(result.GetProperty("choices")[0].GetProperty("text").GetString() == generated);
                    using var replayed = await ApiAsync(http, TextRoute, ApiBody(workers: 1), replay: key);
                    Require(JsonElement.DeepEquals(result, await JsonAsync(replayed)));
                    Require(await StateAsync(group) is { Status: TaskState.Completed, Charges: 1, Earnings: 1, Open: 0 });
                    await ErrorAsync(http, location + "/cancel", HttpStatusCode.Conflict, new { });
                    continue;
                }

                await using var scope = app.Services.CreateAsyncScope();
                var dispatcher = scope.ServiceProvider.GetRequiredService<TaskAssignmentService>();
                database.Clock.Advance(300);
                var failures = await dispatcher.RecoverExpiredAsync(_ct);
                Require(failures.Count == 1 && failures[0] is { TaskFailed: true, WasReassigned: false });
            }
            await ErrorAsync(http, location, HttpStatusCode.Conflict);
            await ErrorAsync(http, TextRoute, HttpStatusCode.Conflict, ApiBody(workers: 1), replay: key);
            Require(await StateAsync(group) is { Status: TaskState.Failed, Earnings: 0, Charges: 0, Open: 0 });
        }
        Console.WriteLine("PASS delivery survives disconnection, explicit owner cancellation, expiry without retries, surrogate pair withheld.");
    }

    private async Task FirstTextRevocationAsync(WebApplication app, HttpClient http)
    {
        using var waiting = await ApiAsync(http, TextRoute, ApiBody(true, 1), key: _other,
            replay: "revoked-first", headers: true);
        Require(waiting.IsSuccessStatusCode);
        var group = await AssignAsync(app, 1);
        await using var session = await TicketsAsync(app, group);
        await StartAsync(session, group);
        await using var db = database.Open();
        Require(await db.ApiKeys.Where(a => a.UserId == "other-owner" && a.IsActive)
            .ExecuteUpdateAsync(setters => setters.SetProperty(a => a.IsActive, false), _ct) == 1);
        await session.Controls[0].SendJsonAsync(MessageKind.Progress,
            new ClusterProgress("inference", 1, 1, 0, Text: "never visible"), _ct);
        using var reader = new StreamReader(await waiting.Content.ReadAsStreamAsync(_ct));
        var failure = await EventAsync(reader);
        Require(failure?.GetProperty("error").GetProperty("code").GetString() == "invalid_api_key");
        Require(await EventAsync(reader) == null);
        Require(await StateAsync(group) is { Status: TaskState.Failed, Earnings: 0, Charges: 0, Open: 0 });
        Console.WriteLine("PASS key revoked during startup cannot receive the first SSE prefix.");
    }

    private async Task DuringOutputRevocationAsync(WebApplication app, HttpClient http)
    {
        var request = new
        {
            model = Model, prompt = "private synthetic text", max_tokens = 2, temperature = 0, worker_count = 1,
            stream = true, stream_options = new { include_usage = true }
        };
        using var waiting = await ApiAsync(http, TextRoute, request, key: _streamKey, replay: "revoked-live", headers: true);
        Require(waiting.IsSuccessStatusCode);
        var location = Present(waiting.Headers.Location).OriginalString;
        var group = await AssignAsync(app, 1);
        await using var session = await TicketsAsync(app, group);
        await StartAsync(session, group);
        using var reader = new StreamReader(await waiting.Content.ReadAsStreamAsync(_ct));
        await session.Controls[0].SendJsonAsync(MessageKind.Progress,
            new ClusterProgress("inference", 1, 2, 0, Text: "syn"), _ct);
        var published = await EventAsync(reader);
        Require(published?.GetProperty("choices")[0].GetProperty("text").GetString() == "sy");
        await using var db = database.Open();
        Require(await db.ApiKeys.Where(a => a.UserId == "stream-owner" && a.IsActive)
            .ExecuteUpdateAsync(setters => setters.SetProperty(a => a.IsActive, false), _ct) == 1);
        database.Clock.Advance(31);
        await session.Controls[0].SendJsonAsync(MessageKind.Progress,
            new ClusterProgress("inference", 2, 2, 0, Text: "synthetic"), _ct);
        var failure = await EventAsync(reader);
        Require(failure?.GetProperty("error").GetProperty("code").GetString() == "invalid_api_key");
        Require(await EventAsync(reader) == null);
        var report = Results(group, [])[0] with
        {
            Calls = 3, TokenCount = 2, Usage = new GenerationUsage(1, [2], ["length"], [1], [null])
        };
        await CompleteAsync(session, group, [report], Task.Delay(250, _ct), sentProgress: true);
        await ErrorAsync(http, location, HttpStatusCode.Unauthorized, key: _streamKey);
        Console.WriteLine("PASS key revoked after the first token cannot receive further text, one durable settlement.");
    }

    private async Task RevokedKeyAsync(WebApplication app, HttpClient http)
    {
        var pending = ApiAsync(http, TextRoute, ApiBody(workers: 1), replay: "revoked-final");
        using var subscribed = await ApiAsync(http, TextRoute, ApiBody(true, 1), replay: "revoked-final", headers: true);
        Require(subscribed.IsSuccessStatusCode);
        var group = await AssignAsync(app, 1);
        await using var session = await TicketsAsync(app, group);
        await StartAsync(session, group);
        await using var db = database.Open();
        Require(await db.ApiKeys.Where(a => a.UserId == ApiOwner && a.IsActive)
            .ExecuteUpdateAsync(setters => setters.SetProperty(a => a.IsActive, false), _ct) == 1);
        await ErrorAsync(http, "/v1/models", HttpStatusCode.Unauthorized);
        await CompleteAsync(session, group, Results(group, []), Task.Delay(250, _ct));
        using var response = await pending;
        await JsonAsync(response, HttpStatusCode.Unauthorized);
        using var reader = new StreamReader(await subscribed.Content.ReadAsStreamAsync(_ct));
        var failure = await EventAsync(reader);
        Require(failure?.GetProperty("error").GetProperty("code").GetString() == "invalid_api_key");
        Require(await EventAsync(reader) == null);
        Console.WriteLine("PASS key revoked after admission cannot retrieve new or stored generation.");
    }
}
