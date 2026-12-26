#if DISPATCH_REAL_PIPELINES
using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.Json;
using InfiniteGPU.Backend.Features.Templates.Infrastructure;
using InfiniteGPU.ClusterTests;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Storage;
using InfiniteGPU.Desktop.Services;
using Microsoft.AspNetCore.SignalR;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private sealed partial class FileScenarios
    {
        // Only the pinned Hub is emulated. The API, database, blob signatures, leases, process
        // confinement, tokenizer, direct links, activation exchange and settlement are real.
        [SupportedOSPlatform("windows")]
        internal async Task MediaClusterAsync(string[] args)
        {
            bool separate = args[^1] == "--separate-pages";
            if (separate) args = args[..^1];
            using var padding = separate ? new SplitRotation(app.Services
                .GetRequiredService<Microsoft.Extensions.Options.IOptions<DispatchOptions>>().Value.CandidateWindow) : null;
            bool queued = args[^1] == "--queued";
            if (queued) args = args[..^1];
            var directory = new DirectoryInfo(args[0]);
            string task = args[1];
            if (task == "text-generation")
            {
                await TextClusterAsync(args);
                return;
            }
            if (task == "text-to-audio")
            {
                await CodecAsync(directory, int.Parse(args[2]), args.Length > 3 ? int.Parse(args[3]) : 1,
                    queued, args.Length > 4 ? int.Parse(args[4]) : 2);
                return;
            }
            byte[] media = await File.ReadAllBytesAsync(args[2], ct);
            int items = args.Length > 3 ? int.Parse(args[3]) : 1;
            string field = task switch
            {
                "text2text-generation" => "text",
                "image-text-to-text" => "image", "video-text-to-text" => "video",
                "automatic-speech-recognition" or "audio-text-to-text" => "audio",
                _ => throw new ArgumentException("Expected a text output.")
            };
            Require(items is 1 or 2 && _second != null);
            using var hub = new HubClient(new RepositoryFixture(directory.FullName));
            _fixtureHub = hub;
            var catalog = await hub.MeasureAsync(await hub.InspectAsync(RepositoryFixture.Repository,
                RepositoryFixture.Revision, ct), new(), ct);
            int output = args.Length > 4 ? int.Parse(args[4]) : 3;
            var bundle = catalog.ForTask(task, output);
            var decoder = Present(bundle.Decoder);
            var model = new Checkpoint("media", bundle.Repository, bundle.Revision, task, true);
            app.Services.GetRequiredService<PipelineMetadataCache>().Remember(model.Repository, model.Revision, catalog);
            var raw = await PostAsync(_general, "/v1/models/inspect", 200, new
            {
                model = model.Repository, revision = model.Revision, pipeline = task, source = "pipeline"
            });
            var signature = Present(raw.Deserialize<ModelSignature>(JsonSerializerOptions.Web));
            Require(signature.Pipeline == task && signature.Source == "pipeline" && signature.Outputs is [{ Name: "text" }]);
            if (task == "audio-text-to-text")
                Require(signature.Inputs is [{ Name: "audio", Optional: false }, { Name: "prompt", Optional: false }]);
            bool cross = decoder.Config.CrossAttention != null;
            bool parallelMedia = field == "video" || bundle.Network?.Hybrid?.ParallelMedia == true || cross;
            int minimum = parallelMedia ? 3 : 2;
            var definition = new TemplateDefinition("pipeline", signature.Model, signature.Inputs, signature.Outputs,
                signature.Revision, task, MaxNewTokens: output, WorkerCount: 2, MaxItems: items,
                Partitioning: new PartitioningOptionsDto { Enabled = true, RequestedStageCount = minimum,
                    MicroBatchCount = parallelMedia ? 2 : 1 });
            var template = await PublishAsync($"media-{Guid.NewGuid():N}", definition);
            string route = $"/v1/templates/{template}";
            var rows = new Dictionary<string, JsonElement>[items];
            for (int i = 0; i < items; i++)
            {
                if (field == "text")
                {
                    string text = await File.ReadAllTextAsync(args[2], ct);
                    rows[i] = new() { [field] = JsonSerializer.SerializeToElement(text) };
                    continue;
                }
                var slot = new { field, extension = Path.GetExtension(args[2]).ToLowerInvariant() switch
                {
                    ".jpg" or ".jpeg" => "jpg", ".mp4" => "mp4", ".wav" => "wav", ".flac" => "flac",
                    _ => field == "image" ? "png" : field == "video" ? "mp4" : "wav"
                } };
                var upload = await PostAsync(_restricted, route + "/inputs", 200, slot);
                var uploadId = await PutAsync(upload, media);
                rows[i] = new() { [field] = JsonSerializer.SerializeToElement(new { uploadId }) };
                if (cross)
                {
                    if (args.Length > 6 && args[6] != "-") rows[i]["language"] = JsonSerializer.SerializeToElement(args[6]);
                }
                else if (task == "audio-text-to-text")
                    rows[i]["prompt"] = JsonSerializer.SerializeToElement(i == 0 ? "What language is spoken?" : "Describe the sound.");
                else if (field != "audio" || i > 0)
                    rows[i]["prompt"] = JsonSerializer.SerializeToElement(args.Length > 4
                        ? i == 0 ? "Describe what you see." : "Describe the scene."
                        : i == 0 ? "v1 v8" : "v5 v2 v6");
            }
            if (task == "audio-text-to-text")
            {
                var invalid = new Dictionary<string, JsonElement> { [field] = rows[0][field] };
                await PostAsync(_restricted, route + "/quotes", 422, new ModelRun(invalid, Version: 1));
                invalid["prompt"] = JsonSerializer.SerializeToElement("  ");
                await PostAsync(_restricted, route + "/quotes", 422, new ModelRun(invalid, Version: 1));
            }
            if (cross && signature.Inputs.Any(f => f.Name == "language"))
            {
                var invalid = new Dictionary<string, JsonElement>(rows[0])
                    { ["language"] = JsonSerializer.SerializeToElement("not-a-language") };
                await PostAsync(_restricted, route + "/quotes", 422, new ModelRun(invalid, Version: 1));
            }
            var submission = await SubmitTextAsync(route, rows, queued);
            var (id, timer) = (submission.Id, submission.Timer);
            if (queued) await ReconnectMediaAsync(id);
            await CheckDecoderPlanAsync(id, ExecutionPlanStatus.Running, true);
            var completed = new List<CompletedStage>();
            var inputs = new Dictionary<string, JsonElement> { [field] = rows[0][field] };
            int parallel = items, stages = minimum;
            sql.Reset();
            sql.CaptureSelectTag = "Dispatch.MediaProjections";
            for (int i = 0; i < stages - 1; i++)
            {
                int left = parallel;
                while (left > 0)
                {
                    var grants = new List<Assignment>();
                    for (int k = 0; k < Math.Min(2, left); ++k) grants.Add(await NextAsync(id));
                    Require(grants.DistinctBy(g => g.Connection).Count() == grants.Count);
                    foreach (var grant in grants)
                    {
                        var job = Present(JsonSerializer.Deserialize<PipelineParameters>(grant.Work.Subtask.ParametersJson,
                            JsonSerializerOptions.Web));
                        // The placement may add encoder boundaries to fit the devices' real memory.
                        if (i == 0 && completed.Count == 0 && grant == grants[0])
                        {
                            stages = Present(job.Partition).Stages.Length;
                            Require(stages >= minimum);
                            Console.WriteLine($"Planned {stages - 1} encoder stages and one decoder group.");
                        }
                        string decoderField = cross ? "language" : "prompt";
                        Require(!job.Inputs.ContainsKey(decoderField) && !job.Pipeline.Inputs.Any(f => f.Name == decoderField));
                    }
                    completed.AddRange(await Task.WhenAll(grants.Select(a =>
                        RunStageAsync(a, model, bundle, directory, field == "text" ? null : media, inputs,
                            field == "text" ? null : field, stages, i, 1))));
                    left -= grants.Count;
                }
                if (i == 0) parallel = completed.Sum(s => s.Response.Windows?.Length ?? 1);
            }
            Console.WriteLine($"Media encoders complete in {timer.Elapsed.TotalSeconds:F2}s, {completed.Count} activations, {items} items.");
            Require(sql.Statements.Count(s => s.StartsWith("-- Dispatch.PipelineSuccessor", StringComparison.Ordinal)) ==
                completed.Count);
            Require(sql.Statements.Count(s => s.StartsWith("-- Dispatch.MediaDecoder", StringComparison.Ordinal)) == 1);
            Require(sql.Statements.Count(s => s.StartsWith("-- Dispatch.MediaProjections", StringComparison.Ordinal)) == 1);
            await using (var scope = app.Services.CreateAsyncScope())
                await sql.InspectPlanAsync("media windows", scope.ServiceProvider.GetRequiredService<AppDbContext>(), ct);

            await VerifyTextGroupAsync(submission, hub, decoder, items, completed.Count, args);
            await CheckDecoderPlanAsync(id, ExecutionPlanStatus.Completed, false);
        }

        private Task DisconnectMediaAsync() => Task.WhenAll(worker.StopAsync(ct), _second!.StopAsync(ct));

        private sealed class SplitRotation : IDisposable
        {
            private readonly List<WorkerConnection> _padding = [];

            public SplitRotation(int window)
            {
                var ids = LiveWorkers.Identifiers().ToHashSet();
                Require(ids.Count == 2);
                for (int page = 0; page < 2; ++page)
                {
                    if (page == 1) LiveWorkers.Next(1);
                    for (int i = 1; i < window; ++i)
                    {
                        var idle = new WorkerConnection(Guid.NewGuid(), Other, $"idle-{page}-{i}", DateTime.UtcNow);
                        _padding.Add(idle);
                        LiveWorkers.Register(idle);
                    }
                }
                Require(LiveWorkers.Next(window).Count(ids.Contains) == 1 &&
                    LiveWorkers.Next(window).Count(ids.Contains) == 1);
                Console.WriteLine($"PASS isolated two real PC connections in separate windows of {window}.");
            }

            public void Dispose()
            {
                foreach (var pc in _padding) LiveWorkers.Remove(pc);
            }
        }

        private async Task ReconnectMediaAsync(Guid id, long availableRam = 16 * GiB, int maxWakeups = 1)
        {
            await using var scope = app.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var queued = await WaitingItems(db, id).ToArrayAsync(ct);
            Require(queued.Length > 0 && queued[0].Spec.Contains("deferredPipeline") &&
                queued.All(s => s.Batch == null) && _work.Reader.Count == 0);
            sql.Reset();
            await Task.WhenAll(worker.StartAsync(ct), _second!.StartAsync(ct));
            await Task.WhenAll(RegisterProviderAsync(worker, Provider, availableRam),
                RegisterProviderAsync(_second, EmptyWallet, availableRam));
            Require(await _work.Reader.WaitToReadAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(15), ct));
            // Separate registrations can wake the dispatcher independently. Each
            // planning pass must still fetch all inputs in at most one query.
            int reads = 0;
            bool probing = false;
            foreach (string command in sql.Statements)
            {
                if (command.StartsWith("-- Dispatch.WaitingInference")) probing = true;
                if (!command.StartsWith("-- Dispatch.WaitingMedia")) continue;
                Require(probing, "Expected a single batch read per waiting inference probe.");
                probing = false;
                reads++;
            }
            Require(reads >= 1 && reads <= maxWakeups, $"Unexpected number of waiting media reads: {reads}.");
            Console.WriteLine($"PASS offline media refit of {queued.Length} inputs, one batch read per probe ({reads}).");
        }

        private async Task CheckDecoderPlanAsync(Guid id, ExecutionPlanStatus state, bool pending)
        {
            await using var scope = app.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var plan = await TestQueries.Plan(db, id, ct);
            Require(plan.Status == state && plan.HasDecoder == pending && plan.Finished == (state == ExecutionPlanStatus.Completed));
        }

        [SupportedOSPlatform("windows")]
        private async Task TextClusterAsync(string[] args)
        {
            var hub = app.Services.GetRequiredService<HubClient>();
            var catalog = await hub.InspectAsync(RepositoryFixture.Repository, RepositoryFixture.Revision, ct);
            app.Services.GetRequiredService<PipelineMetadataCache>().Remember(catalog.Repository, catalog.Revision, catalog);
            var decoder = Present(catalog.Decoder);
            var raw = await PostAsync(_general, "/v1/models/inspect", 200, new
            {
                model = catalog.Repository, revision = catalog.Revision, pipeline = "text-generation", source = "huggingface"
            });
            var signature = Present(raw.Deserialize<ModelSignature>(JsonSerializerOptions.Web));
            Require(signature.Source == "language" && signature.Pipeline == "text-generation" &&
                signature.Inputs is [{ Name: "prompt" }] && signature.Outputs is [{ Name: "text" }]);
            int items = args.Length > 3 ? int.Parse(args[3]) : 1;
            int output = args.Length > 4 ? int.Parse(args[4]) : 3;
            var definition = new TemplateDefinition(signature.Source, signature.Model, signature.Inputs, signature.Outputs,
                signature.Revision, signature.Pipeline, MaxNewTokens: output, WorkerCount: 2, MaxItems: items);
            var template = await PublishAsync($"language-{Guid.NewGuid():N}", definition);
            string prompt = await File.ReadAllTextAsync(args[2], ct);
            var rows = Enumerable.Range(0, items).Select(_ => new Dictionary<string, JsonElement>
                { ["prompt"] = JsonSerializer.SerializeToElement(prompt) }).ToArray();
            var submission = await SubmitTextAsync($"/v1/templates/{template}", rows);
            await VerifyTextGroupAsync(submission, hub, decoder, items, 0, args);
        }

        private sealed record TextSubmission(Guid Id, Stopwatch Timer, ModelRun Run, string Route, string Key, decimal Ceiling);

        private async Task<TextSubmission> SubmitTextAsync(string route, Dictionary<string, JsonElement>[] rows,
            bool queued = false)
        {
            var run = rows.Length == 1 ? new ModelRun(rows[0], Version: 1) : new ModelRun(Items: rows, Version: 1);
            var quote = await PostAsync(_restricted, route + "/quotes", 200, run);
            var ceiling = Amount(quote, "maximumUsd");
            if (queued)
            {
                await DisconnectMediaAsync();
                var offline = await PostAsync(_restricted, route + "/quotes", 200, run);
                if (quote.GetProperty("unit").GetString() == "token")
                    Require(quote.GetProperty("units").GetInt32() == offline.GetProperty("units").GetInt32() &&
                        ceiling == Amount(offline, "maximumUsd"));
                else quote = offline;
                ceiling = Amount(quote, "maximumUsd");
            }
            run = run with { QuoteId = quote.GetProperty("quoteId").GetString(), MaxCostUsd = ceiling };
            var key = Guid.NewGuid().ToString("N");
            var timer = Stopwatch.StartNew();
            var ticket = await PostAsync(_restricted, route + "/runs", 202, run, key);
            var id = ticket.GetProperty("taskId").GetGuid();
            return new(id, timer, run, route, key, ceiling);
        }

        [SupportedOSPlatform("windows")]
        private async Task VerifyTextGroupAsync(TextSubmission submission, HubClient hub, HubRevision decoder,
            int items, int activations, string[] args)
        {
            var (id, timer, run, route, key, ceiling) = submission;
            string task = args[1];
            var (layers, reports) = await RunGroupAsync(id, hub, decoder);
            timer.Stop();
            var result = await ResultsAsync(_restricted, id, items);
            var texts = result.EnumerateArray().Select(r => r.GetProperty("outputs").GetProperty("text").GetString()).ToArray();
            Require(texts.Length == items && texts.All(t => t != null));
            if (args.Length > 4) Console.WriteLine(JsonSerializer.Serialize(texts));
            if (args.Length > 5 && args[5] != "-")
            {
                string expected = (await File.ReadAllTextAsync(args[5], ct)).Trim();
                Require(texts.All(t => string.Equals(expected.ReplaceLineEndings(), t!.Trim().ReplaceLineEndings(), StringComparison.Ordinal)));
            }
            var receipt = await GetAsync(_restricted, $"/v1/runs/{id}/receipt");
            var charged = Amount(receipt, "chargedUsd");
            Require(charged > 0 && charged <= ceiling && charged == Amount(receipt, "providerUsd") + Amount(receipt, "feeUsd") &&
                Amount(receipt, "reservedUsd") == 0 && receipt.GetProperty("lines").GetArrayLength() == activations + layers.Length &&
                !receipt.GetProperty("transfersBilled").GetBoolean());
            var replay = await PostAsync(_restricted, route + "/runs", 202, run, key);
            Require(replay.GetProperty("taskId").GetGuid() == id);
            Console.WriteLine($"PASS {task}, {items} items, {activations} encoder leases, decoder {string.Join('/', layers.Select(l => l.LayerCount))}, " +
                $"weights {reports.Sum(r => r.Bytes)}, direct links {reports.Sum(r => r.DirectLinks)}, {timer.Elapsed.TotalSeconds:F2}s, " +
                $"lengths {string.Join('/', texts.Select(t => t!.Length))}, synthetic settlement and replay.");
        }

        [SupportedOSPlatform("windows")]
        private async Task<(LanguageStageDto[] Layers, LanguageNodeReceipt[] Reports)> RunGroupAsync(Guid id, HubClient hub, HubRevision decoder,
            int count = 2)
        {
            if (count == 1)
            {
                var workItem = await NextAsync(id);
                var stage = Present(workItem.Work.Subtask.ExecutionSpec?.Language);
                Require(stage.Count == 1 && stage.LayerCount == decoder.Config.NumHiddenLayers);
                return ([stage], await RunAssignedDecodersAsync(id, hub, decoder, [workItem]));
            }
            var workers = new[] { await NextAsync(id), await NextAsync(id) };
            var layers = workers.Select(a => Present(a.Work.Subtask.ExecutionSpec?.Language)).OrderBy(s => s.Index).ToArray();
            if (layers[1].FirstLayer == 0)
                return (layers, await RunAssignedDecodersAsync(id, hub, decoder, workers));
            Require(layers[0].FirstLayer == 0 && layers[1].FirstLayer == layers[0].LayerCount &&
                layers.Sum(l => l.LayerCount) == decoder.Config.NumHiddenLayers && workers[0].Connection != workers[1].Connection);
            var reports = await Task.WhenAll(workers.Select(a => RunDecoderAsync(a, hub, decoder)));
            Require(reports.All(r => r.Transferred == 0) && reports[0].ProcessId != reports[1].ProcessId);
            var shape = decoder.Config.Shape;
            var work = new Workload(Math.Min(64, shape.Context), 1, ReturnToEmbedding: shape.Tied,
                SourceWeightBytes: decoder.Config.SourceWeightBytes);
            long assigned = layers.Sum(l => PipelinePlanner.StoredBytes(shape, work, new(l.FirstLayer, l.LayerCount)));
            Require(reports.Sum(r => r.Bytes) == assigned);
            return (layers, reports);
        }

        [SupportedOSPlatform("windows")]
        private async Task<LanguageNodeReceipt[]> RunAssignedDecodersAsync(Guid id, HubClient hub, HubRevision decoder,
            Assignment[] workers)
        {
            await using var scope = app.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var job = await TensorCheckpoint.AssignmentAsync(db, id, ct);
            int count = workers.Length;
            Require(workers.DistinctBy(w => w.Connection).Count() == count &&
                job.Layers.Length == count && job.TensorParallel == (count > 1));
            var receipts = await Task.WhenAll(workers.Select(w =>
            {
                var stage = Present(w.Work.Subtask.ExecutionSpec?.Language);
                Require(stage.FirstLayer == 0 && stage.LayerCount == decoder.Config.NumHiddenLayers && stage.Count == count);
                return RunDecoderAsync(w, hub, decoder, new(job.Model.Config, job.Workload, job.Layers[stage.Index]));
            }));
            long total = job.Layers.Sum(range => PipelinePlanner.StoredBytes(job.Model.Config.Shape, job.Workload, range));
            Require(receipts.Sum(r => r.Bytes) == total && receipts.All(r => r.Transferred == 0) &&
                receipts.DistinctBy(r => r.ProcessId).Count() == count);
            Require(await TensorCheckpoint.ReleasedLeases(db, id, ct) == count);
            return receipts;
        }

        [SupportedOSPlatform("windows")]
        private async Task<LanguageNodeReceipt> RunDecoderAsync(Assignment assignment, HubClient hub, HubRevision decoder,
            StageDefinition? assigned = null)
        {
            var work = assignment.Work;
            var stage = Present(work.Subtask.ExecutionSpec?.Language);
            Require((assigned != null || stage.Count == 2) && stage.PeakBytes <= (long)DecoderLimitMiB << 20);
            var root = Directory.CreateTempSubdirectory("InfiniteGPU-Cooperative-Media-");
            using var life = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var heartbeat = MaintainLeaseAsync(assignment.Connection, work, life.Token);
            try
            {
                var timer = Stopwatch.StartNew();
                // Populate each private cache with exactly the assigned range using the production Hub client.
                var shape = decoder.Config.Shape;
                int context = Math.Min(64, shape.Context);
                var load = new Workload(context, Math.Min(16, context), ReturnToEmbedding: shape.Tied,
                    SourceWeightBytes: decoder.Config.SourceWeightBytes) { StreamWeights = true };
                var def = assigned ?? new StageDefinition(decoder.Config, load, new(stage.FirstLayer, stage.LayerCount));
                using (var cache = new TensorCache(root.FullName, 32 * GiB))
                {
                    var manifest = await cache.ManifestAsync(hub, decoder, def, ct);
                    if (stage.Index == 0) await cache.FetchTokenizerAsync(hub, decoder, ct);
                    var transfer = await cache.FetchAsync(hub, manifest, (long)DecoderLimitMiB << 20, ct);
                    Require(transfer.AssignedBytes == manifest.Weights.Sum(t => t.Slice.Length));
                    Console.WriteLine($"Stage {stage.Index} prepared {manifest.Weights.Length} tensors, {transfer.AssignedBytes} bytes " +
                        $"in {timer.Elapsed.TotalSeconds:F2}s. Reserved {stage.PeakBytes / 1048576d:F1}/{DecoderLimitMiB} MiB.");
                }
                var node = new LanguageNodeClient(http, new LanguageNodeSettings
                {
                    Enabled = true, MemoryMiB = DecoderLimitMiB, CacheMiB = 32768, Threads = 1, ContextTokens = 32768,
                    ProjectionDevice = "cpu", DirectXMiB = 128, MaxSeconds = 1800, DirectConnections = true
                }, Path.Combine(AppContext.BaseDirectory, "Language", "InfiniteGPU.Node.exe"),
                    "infinitegpu.blob.core.windows.net", root.FullName, true);
                timer.Restart();
                var report = await node.RunAsync(work, assignment.Identity, (_, _) => Task.CompletedTask, ct);
                Console.WriteLine($"Stage {stage.Index} ready and complete in {timer.Elapsed.TotalSeconds:F2}s, " +
                    $"{report.Transferred} downloaded, {report.Sent} sent, {report.Received} received.");
                return report;
            }
            finally
            {
                await life.CancelAsync();
                try { await heartbeat; } catch (HubException) when (life.IsCancellationRequested) { }
                root.Delete(true);
            }
        }
    }
}
#endif
