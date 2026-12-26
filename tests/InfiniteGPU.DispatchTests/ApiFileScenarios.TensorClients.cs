#if DISPATCH_REAL_PIPELINES
using System.Text.Json;
using Microsoft.AspNetCore.SignalR.Client;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private sealed partial class FileScenarios
    {
        private enum TensorClient { Api, Studio, Desktop }
        private sealed record TensorRun(Guid Id, TensorClient Client, JsonElement Quote, string? Thread = null);

        private async Task CompareTargetsAsync(Func<RunTarget, Task> compare,
            Func<HubConnection, Task>? configure = null)
        {
            if (configure != null) await configure(worker);
            await using (var other = Socket(app, EmptyWallet, "tensor-network"))
            {
                await JoinSpareAsync(other, EmptyWallet);
                if (configure != null) await configure(other);
                await compare(RunTarget.Network);
            }
            await using var own = Socket(app, Requester, "tensor-local");
            await JoinSpareAsync(own, Requester);
            if (configure != null) await configure(own);
            await compare(RunTarget.Mixed);
            await using var sibling = Socket(app, Requester, "tensor-local-2");
            await JoinSpareAsync(sibling, Requester);
            if (configure != null) await configure(sibling);
            await compare(RunTarget.Personal);
        }

        private async Task<TensorRun> SubmitTensorAsync(TensorClient client, TemplateDefinition definition,
            Dictionary<string, JsonElement> inputs)
        {
            string name = $"tensor-{definition.Target}-{Guid.NewGuid():N}";
            if (client == TensorClient.Studio)
            {
                var studio = await PostAsync(_owner, "/api/studios", 200, new { name, definition });
                var conversations = $"/api/studios/{studio.GetProperty("id").GetGuid()}/conversations";
                var thread = await PostAsync(_owner, conversations, 200, new { title = name });
                string path = conversations + "/" + thread.GetProperty("id").GetGuid();
                var request = new { requestId = Guid.NewGuid(), position = 0, inputs };
                var quote = await PostAsync(_owner, path + "/quote", 200, request);
                var turn = new { request.requestId, request.position, inputs, quoteId = quote.GetProperty("quoteId") };
                var ticket = await PostAsync(_owner, path + "/turns", 200, turn);
                var id = ticket.GetProperty("taskId").GetGuid();
                var replay = await PostAsync(_owner, path + "/turns", 200, turn);
                Require(replay.GetProperty("taskId").GetGuid() == id);
                return new(id, client, quote, path);
            }
            if (client == TensorClient.Desktop)
            {
                string path = definition.Target switch
                {
                    RunTarget.Mixed => "/api/mixed/model-runs",
                    RunTarget.Personal => "/api/personal/model-runs",
                    _ => "/api/model-runs"
                };
                // A desktop call selects its destination in the authenticated route.
                definition = definition with { Target = RunTarget.Network };
                var taskId = Guid.NewGuid();
                var run = new ModelRun(inputs);
                var quote = await PostAsync(_owner, path + "/quote", 200, new { taskId, definition, run });
                run = run with { QuoteId = quote.GetProperty("quoteId").GetString() };
                var ticket = await PostAsync(_owner, path, 202, new { taskId, definition, run }, name);
                Require(ticket.GetProperty("taskId").GetGuid() == taskId);
                return new(taskId, client, quote);
            }
            else
            {
                var id = await PublishAsync(name, definition);
                var path = $"/v1/templates/{id}";
                var run = new ModelRun(inputs, Version: 1);
                var quote = await PostAsync(_restricted, path + "/quotes", 200, run);
                var ticket = await PostAsync(_restricted, path + "/runs", 202, run with
                {
                    QuoteId = quote.GetProperty("quoteId").GetString()
                }, Guid.NewGuid().ToString("N"));
                return new(ticket.GetProperty("taskId").GetGuid(), client, quote);
            }
        }

        private async Task CheckTensorReceiptAsync(TensorRun run, RunTarget target, int stages, int items = 1)
        {
            string task = $"/api/tasks/{run.Id}";
            var receipt = run.Client == TensorClient.Api
                ? await GetAsync(_restricted, $"/v1/runs/{run.Id}/receipt")
                : await GetAsync(_owner, task + "/receipt");
            var lines = receipt.GetProperty("lines").EnumerateArray().ToArray();
            var charged = Amount(receipt, "chargedUsd");
            Require(Amount(receipt, "reservedUsd") == 0 && lines.Length == stages && !receipt.GetProperty("transfersBilled").GetBoolean());
            Require((charged == 0) == (target == RunTarget.Personal) && charged <= Amount(run.Quote, "maximumUsd"));
            Require(charged == Amount(receipt, "providerUsd") + Amount(receipt, "feeUsd") &&
                charged == lines.Sum(line => Amount(line, "chargedUsd")));
            var local = lines.Where(line => line.GetProperty("ownDevice").GetBoolean()).ToArray();
            Require(local.All(line => Amount(line, "chargedUsd") == 0 && Amount(line, "providerUsd") == 0));
            if (target == RunTarget.Personal) Require(local.Length == stages);
            if (target == RunTarget.Network) Require(local.Length == 0);
            if (run.Quote.GetProperty("outputUnits").GetInt32() == items)
                Require(lines.Sum(line => line.GetProperty("outputUnits").GetInt32()) == items);
        }

        private async Task<JsonElement> TensorResultAsync(TensorRun run, string field, RunTarget target, int stages)
        {
            await CheckTensorReceiptAsync(run, target, stages);
            string task = $"/api/tasks/{run.Id}";
            if (run.Client == TensorClient.Desktop)
            {
                await GetAsync(_outsider, task + "/results", 404);
                var files = await GetAsync(_owner, task + "/results");
                var file = files.EnumerateArray().Single();
                Require(file.GetProperty("name").GetString() == field);
                var payload = Present(file.GetProperty("payload").GetString());
                return file.GetProperty("format").GetString() == "json"
                    ? JsonSerializer.Deserialize<JsonElement>(payload) : JsonSerializer.SerializeToElement(payload);
            }
            JsonElement items;
            if (run.Client == TensorClient.Studio)
            {
                string path = $"{run.Thread}/turns/{run.Id}";
                await GetAsync(_outsider, path, 404);
                var completed = await GetAsync(_owner, path);
                items = completed.GetProperty("items");
            }
            else items = await ResultsAsync(_restricted, run.Id, 1);
            var output = items.EnumerateArray().Single().GetProperty("outputs").EnumerateObject().Single();
            Require(output.Name == field);
            return output.Value;
        }
    }
}
#endif
