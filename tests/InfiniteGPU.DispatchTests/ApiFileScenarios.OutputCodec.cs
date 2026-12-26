#if DISPATCH_REAL_PIPELINES
using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.Json;
using InfiniteGPU.Backend.Features.Templates.Infrastructure;
using InfiniteGPU.Compute.Hub;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private sealed partial class FileScenarios
    {
        [SupportedOSPlatform("windows")]
        private async Task CodecAsync(DirectoryInfo directory, int stages, int items, bool queued, int workers)
        {
            Require(stages >= 2 && items is 1 or 2 && workers is 1 or 2 && _second != null);
            const string task = "text-to-audio";
            const int output = 5;
            using var hub = new HubClient(new RepositoryFixture(directory.FullName));
            _fixtureHub = hub;
            var catalog = await hub.MeasureAsync(await hub.InspectAsync(RepositoryFixture.Repository,
                RepositoryFixture.Revision, ct), new(), ct);
            var bundle = catalog.ForTask(task, output);
            var decoder = Present(bundle.CodebookDecoder);
            var model = new Checkpoint("codes", bundle.Repository, bundle.Revision, task, true);
            app.Services.GetRequiredService<PipelineMetadataCache>().Remember(model.Repository, model.Revision, catalog);
            var raw = await PostAsync(_general, "/v1/models/inspect", 200, new
            {
                model = model.Repository, revision = model.Revision, pipeline = task, source = "pipeline"
            });
            var signature = Present(raw.Deserialize<ModelSignature>(JsonSerializerOptions.Web));
            Require(signature.Pipeline == task && signature.Source == "pipeline" && signature.Outputs is [{ Name: "audio" }]);
            var definition = new TemplateDefinition("pipeline", signature.Model, signature.Inputs, signature.Outputs,
                signature.Revision, task, MaxNewTokens: output, WorkerCount: workers, MaxItems: items,
                Partitioning: new PartitioningOptionsDto { Enabled = true, RequestedStageCount = stages, MicroBatchCount = 1 });
            var template = await PublishAsync($"codes-{Guid.NewGuid():N}", definition);
            string route = $"/v1/templates/{template}";
            var rows = new Dictionary<string, JsonElement>[items];
            for (int i = 0; i < items; i++)
                rows[i] = new() { ["text"] = JsonSerializer.SerializeToElement(i == 0 ? "v6 v7 v8" : "v5 v9 v2") };
            var run = items == 1 ? new ModelRun(rows[0], Version: 1) : new ModelRun(Items: rows, Version: 1);
            if (queued) await DisconnectMediaAsync();
            var quote = await PostAsync(_restricted, route + "/quotes", 200, run);
            var ceiling = Amount(quote, "maximumUsd");
            run = run with { QuoteId = quote.GetProperty("quoteId").GetString(), MaxCostUsd = ceiling };
            var key = Guid.NewGuid().ToString("N");
            var timer = Stopwatch.StartNew();
            var ticket = await PostAsync(_restricted, route + "/runs", 202, run, key);
            var id = ticket.GetProperty("taskId").GetGuid();
            if (queued) await ReconnectMediaAsync(id);
            await CheckDecoderPlanAsync(id, ExecutionPlanStatus.Running, true);
            sql.Reset();
            sql.CaptureSelectTag = "Dispatch.OutputCodec";
            var (layers, reports) = await RunGroupAsync(id, hub, decoder, workers);
            Console.WriteLine($"Code predictor complete in {timer.Elapsed.TotalSeconds:F2}s, {items} matrices.");
            Require(sql.Statements.Count(s => s.StartsWith("-- Dispatch.OutputCodec", StringComparison.Ordinal)) == 1);
            await using (var scope = app.Services.CreateAsyncScope())
                await sql.InspectPlanAsync("codec release", scope.ServiceProvider.GetRequiredService<AppDbContext>(), ct);
            await CheckDecoderPlanAsync(id, ExecutionPlanStatus.Running, false);
            var pending = await GetAsync(_restricted, $"/v1/runs/{id}/receipt");
            Require(Amount(pending, "reservedUsd") > 0 && Amount(pending, "chargedUsd") == 0);
            CompletedStage[] last = [];
            for (int index = 1; index < stages; index++)
            {
                var ready = new SortedDictionary<int, Assignment>();
                for (int m = 0; m < items; m++)
                {
                    var assignment = await NextAsync(id);
                    var job = Present(JsonSerializer.Deserialize<PipelineParameters>(assignment.Work.Subtask.ParametersJson,
                        JsonSerializerOptions.Web));
                    Require(job.Inputs.Count == 0 && job.Pipeline.Inputs.Length == 0 && job.Partition?.Input != null);
                    Require(ArtifactReference.TryParse(job.Partition!.Input!.FileUrl, out var matrix));
                    int position = index == 1
                        ? Enumerable.Range(0, items).FirstOrDefault(i => matrix.InputName == PipelinePartition.OutputName(i, items), -1)
                        : Array.FindIndex(last, part => part.Id == matrix.SubtaskId);
                    Require(position >= 0 && matrix.TaskId == id && ready.TryAdd(position, assignment));
                }
                Require(ready.Values.Select(g => g.Connection).Distinct().Count() == ready.Count);
                last = await Task.WhenAll(ready.Values.Select(g =>
                    RunStageAsync(g, model, bundle, directory, null, [], "text", stages, index, 1)));
            }
            timer.Stop();
            var result = await ResultsAsync(_restricted, id, items);
            for (int i = 0; i < items; i++)
            {
                var value = result[i].GetProperty("outputs").GetProperty("audio");
                var uri = Local(value.GetProperty("url").GetString());
                var bytes = await http.GetByteArrayAsync(uri, ct);
                Require(bytes.Length > 44 && bytes.AsSpan().SequenceEqual(Present(last[i].Response.Binary)) &&
                    bytes.AsSpan(44).IndexOfAnyExcept((byte)0) < 0);
            }
            var receipt = await GetAsync(_restricted, $"/v1/runs/{id}/receipt");
            var charged = Amount(receipt, "chargedUsd");
            Require(charged > 0 && charged <= ceiling && charged == Amount(receipt, "providerUsd") + Amount(receipt, "feeUsd") &&
                Amount(receipt, "reservedUsd") == 0 && receipt.GetProperty("lines").GetArrayLength() == (stages - 1) * items + layers.Length &&
                !receipt.GetProperty("transfersBilled").GetBoolean());
            await CheckDecoderPlanAsync(id, ExecutionPlanStatus.Completed, false);
            var replay = await PostAsync(_restricted, route + "/runs", 202, run, key);
            Require(replay.GetProperty("taskId").GetGuid() == id);
            Console.WriteLine($"PASS {task}, {items} items, decoder {string.Join('/', layers.Select(l => l.LayerCount))}, " +
                $"weights {reports.Sum(r => r.Bytes)}, direct links {reports.Sum(r => r.DirectLinks)}, {stages - 1} codec stages, " +
                $"{timer.Elapsed.TotalSeconds:F2}s, silent PCM, one settlement and replay.");
        }
    }
}
#endif
