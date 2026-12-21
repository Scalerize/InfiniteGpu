using System.Text.Json;
using InfiniteGPU.Backend.Features.Language.Application;
using InfiniteGPU.Backend.Features.Language.Domain;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Transport;
using Microsoft.AspNetCore.Builder;

namespace InfiniteGPU.ExecutionTests;

internal sealed partial class BrokerScenarios
{
    private async Task TerminationAsync(WebApplication app, HttpClient http)
    {
        var ids = new HashSet<Guid>();
        database.Sql.Reset();
        foreach (bool immediate in new[] { true, false })
        {
            var request = new
            {
                model = Model, prompt = "private synthetic text", worker_count = 1, stream = true,
                stream_options = new { include_usage = true }
            };
            using var response = await ApiAsync(http, TextRoute, request, headers: true);
            Require(response.IsSuccessStatusCode);
            var group = await AssignAsync(app, 1);
            Require(ids.Add(group.Job.TaskId) && group.Job.MaxNewTokens == 64 &&
                group.Job.Model.Config.IsEnd(43) && group.Job.Model.Config.IsEnd(44));
            await using var session = await TicketsAsync(app, group);
            await StartAsync(session, group);
            int generated = immediate ? 1 : 23;
            string expected = immediate ? "" : "The end follows more than sixteen generated tokens.";
            await session.Controls[0].SendJsonAsync(MessageKind.Progress,
                new ClusterProgress("inference", generated, 64, 0, Text: expected), _ct);
            var usage = new GenerationUsage(2, [generated], ["stop"], [2], [immediate ? 43 : 44]);
            var report = Results(group, [])[0] with
            {
                Calls = generated + 1, TokenCount = generated + 1, Text = expected, Usage = usage
            };
            var member = new ReservedMember(ApiOwner, group.Leases[0], session.Assignments[0],
                16L << 30, database.Clock.GetUtcNow().UtcDateTime, null, ApiCompletion: true);
            var ready = new WorkerReady(1, 0, 1, 1, 1, 0, 64);
            RunReports.Check(member, ready, report, 64, 1);
            foreach (var invalid in new[]
            {
                usage with { FinishReasons = ["length"] }, usage with { EndTokenIds = [null] },
                usage with { EndTokenIds = [42] }, usage with { PromptTokensBySequence = [3] },
                usage with { EndTokenIds = null }, usage with { PromptTokensBySequence = null },
                usage with { PromptTokensBySequence = null, EndTokenIds = null }
            })
            {
                try { RunReports.Check(member, ready, report with { Usage = invalid }, 64, 1); }
                catch (InvalidDataException) { continue; }
                throw new InvalidOperationException("The terminal receipt must match the model and actual token counts.");
            }
            RejectExtraForward(group.Job, report, generated);
            await CompleteAsync(session, group, [report], Task.Delay(250, _ct), sentProgress: true);
            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(_ct));
            var final = await FinishEventsAsync(reader, 1, 2, generated);
            Require(final.Text.Single() == expected && final.Reasons.Single() == "stop");
            Require(await StateAsync(group) is { Status: TaskState.Completed, Charges: 1, Earnings: 1, Open: 0 });
        }
        Require(ids.Count == 2 && database.Sql.Statements.Count(q => q.Contains("INSERT INTO [Tasks]")) == 2);
        Console.WriteLine("PASS identical requests without a key create distinct jobs, immediate EOS, 23 tokens, invalid end IDs and excess calls.");

        static void RejectExtraForward(ClusterJob job, WorkerResult result, int progress)
        {
            try { ExecutionRoom.ValidateGroup(job, 64, progress, [result with { Calls = result.Calls + 1 }], []); }
            catch (InvalidDataException) { return; }
            throw new InvalidOperationException("A forward pass after EOS was accepted.");
        }

        await BatchTerminationAsync(app, http);
    }

    private async Task BatchTerminationAsync(WebApplication app, HttpClient http)
    {
        database.Sql.Reset();
        using var response = await ApiAsync(http, TextRoute, new
        {
            model = Model, prompt = new[] { "a", "b", "c" }, worker_count = 1,
            stream = true, stream_options = new { include_usage = true }
        }, headers: true);
        Require(response.IsSuccessStatusCode);
        var group = await AssignAsync(app, 1);
        await using var session = await TicketsAsync(app, group);
        await ConnectAsync(session, group, expectedPrompt: "\"a\"\n\"b\"\n\"c\"");
        await BeginAsync(session, group);
        var job = group.Job;
        Require(job is { SequenceCount: 3, MaxNewTokens: 21 });
        int context = job.Workload.ContextTokens;
        int total = job.MaxNewTokens * 3;
        int[] prompts = [3, context, 1];
        int[] generated = [3, 1, 21];
        string[] output = ["stopped at EOS", "context full", "budget used"];
        string[] reasons = ["stop", "length", "length"];
        int calls = prompts.Sum(n => 1 + (n - 1) / job.Workload.ChunkTokens) + generated.Sum();
        var receipt = Results(group, [])[0] with
        {
            Calls = calls, TokenCount = prompts.Sum() + generated.Sum() - 3, Text = JsonSerializer.Serialize(output),
            Usage = new GenerationUsage(prompts.Sum(), generated, reasons, prompts, [43, null, null])
        };
        await session.Controls[0].SendJsonAsync(MessageKind.Progress,
            new ClusterProgress("inference", total, total, 0), _ct);
        await CompleteAsync(session, group, [receipt], Task.Delay(250, _ct), sentProgress: true);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(_ct));
        var final = await FinishEventsAsync(reader, 3, prompts.Sum(), generated.Sum());
        Require(final.Text.SequenceEqual(output) && final.Reasons.SequenceEqual(reasons));
        Require(database.Sql.Statements.Count(q => q.Contains("INSERT INTO [Tasks]")) == 1);
        Console.WriteLine("PASS one SQL task for a batch, termination per sequence at EOS, remaining context and safety budget.");
    }
}
