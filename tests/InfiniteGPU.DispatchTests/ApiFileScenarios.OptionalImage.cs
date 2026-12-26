#if DISPATCH_REAL_PIPELINES
using System.Runtime.Versioning;
using System.Text.Json;
using InfiniteGPU.Backend.Features.Templates.Infrastructure;
using InfiniteGPU.ClusterTests;
using InfiniteGPU.Compute.Hub;
using Microsoft.AspNetCore.SignalR.Client;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private sealed partial class FileScenarios
    {
        // Use the "first" checkpoint produced by NativeTests grid-checks. The same pinned
        // model exposes a vision pipeline and an independently runnable language decoder.
        [SupportedOSPlatform("windows")]
        internal async Task OptionalImageAsync(DirectoryInfo source)
        {
            var hub = app.Services.GetRequiredService<HubClient>();
            _fixtureHub = hub;
            var catalog = await hub.MeasureAsync(await hub.InspectAsync(RepositoryFixture.Repository,
                RepositoryFixture.Revision, ct), new(), ct);
            const string task = "image-text-to-text";
            catalog = catalog with { Tag = task };
            app.Services.GetRequiredService<PipelineMetadataCache>().Remember(catalog.Repository, catalog.Revision, catalog);
            var decoder = Present(catalog.Decoder);
            Require(catalog.Network?.GridPrompt != null && decoder.Config.Delta != null);
            var lookup = new { model = catalog.Repository, revision = catalog.Revision, source = "huggingface" };
            var raw = await PostAsync(_owner, "/api/models/inspect", 200, lookup);
            var form = Present(raw.Deserialize<ModelSignature>(JsonSerializerOptions.Web));
            Require(form.Source == "pipeline" && form.Pipeline == task && form.Inputs is
                [{ Name: "image", Optional: true }, { Name: "prompt", Optional: true }] &&
                form.Outputs is [{ Name: "text", Kind: "text" }]);
            var explicitText = await PostAsync(_general, "/v1/models/inspect", 200, new
            {
                lookup.model, lookup.revision, lookup.source, pipeline = "text-generation"
            });
            var text = Present(explicitText.Deserialize<ModelSignature>(JsonSerializerOptions.Web));
            Require(text.Source == "language" && text.Outputs.SequenceEqual(form.Outputs));
            const string prompt = "1 + 1 =";
            Dictionary<string, JsonElement> inputs = new() { ["prompt"] = JsonSerializer.SerializeToElement(prompt) };
            await CapacityAsync(worker, DecoderLimitMiB);
            var reference = await GenerateAsync(text, TensorClient.Api, RunTarget.Network, worker);
            const string imagePrompt = "v8 token9 v9";
            var (imageRun, imageRow) = await SubmitImageRowsAsync(Definition(form, RunTarget.Network), imagePrompt);
            var visual = await PipelineAsync(imageRun, task, imageRow, Image);
            Require(visual != reference.Text, "Use distinct fixture predictions to detect reordered batch output.");
            Console.WriteLine("PASS uploaded image retains the vision pipeline and returns text.");
            await using (var second = Socket(app, EmptyWallet, "optional-image-network"))
            {
                await JoinSecondAsync(second);
                await CapacityAsync(second, DecoderLimitMiB);
                await MixedImageRowsAsync(source, catalog, Definition(form, RunTarget.Network), inputs,
                    imagePrompt, reference.Text, visual);
            }
            await FallbackAsync();
            await using (var local = Socket(app, Requester, "optional-image-pair"))
            {
                await JoinSpareAsync(local, Requester);
                await CapacityAsync(local, DecoderLimitMiB);
                await MixedImageRowsAsync(source, catalog, Definition(form, RunTarget.Personal), inputs,
                    imagePrompt, reference.Text, visual);
                await SplitAsync(RunTarget.Mixed, local, worker);
                await using var sibling = Socket(app, Requester, "optional-image-sibling");
                await JoinSpareAsync(sibling, Requester);
                await SplitAsync(RunTarget.Personal, local, sibling);
                await PreferredAsync(local, sibling);
            }
            await RegisterProviderAsync(worker, Provider, 4 * GiB);
            await CompareAsync(RunTarget.Network, worker);
            await CompareAsync(RunTarget.Mixed, worker);
            await worker.StopAsync(ct);
            await using var own = Socket(app, Requester, "optional-image-local");
            await JoinSpareAsync(own, Requester);
            await CapacityAsync(own, DecoderLimitMiB);
            await CompareAsync(RunTarget.Personal, own);

            static TemplateDefinition Definition(ModelSignature model, RunTarget target) =>
                new(model.Source, model.Model, model.Inputs, model.Outputs, model.Revision, model.Pipeline,
                    MaxNewTokens: 1, Target: target);

            static void CheckQuote(JsonElement quote, int allowance, int? bytes = null)
            {
                Require(quote.GetProperty("profile").GetString() == "decoder-cpu" &&
                    quote.GetProperty("unit").GetString() == "token" &&
                    quote.GetProperty("outputUnits").GetInt32() == 1 && !quote.GetProperty("transfersBilled").GetBoolean());
                Require(allowance > 0 && quote.GetProperty("units").GetInt32() == (bytes ?? prompt.Length) + allowance);
            }

            async Task CompareAsync(RunTarget target, HubConnection active)
            {
                foreach (var client in Enum.GetValues<TensorClient>())
                {
                    var result = await GenerateAsync(form, client, target, active);
                    Require(result == reference);
                    Console.WriteLine($"PASS {client} {target} prompt only on one 4 GiB PC matches native text generation.");
                }
            }

            async Task SplitAsync(RunTarget target, HubConnection first, HubConnection second)
            {
                // After safety margins each PC can cache 52% of this checkpoint. The two
                // contiguous halves are unbalanced, but a pair of tensor slices fits.
                long disk = (reference.Bytes + decoder.VocabularyBytes) * 65 / 100;
                await RegisterProviderAsync(first, Requester, 4 * GiB, disk);
                await RegisterProviderAsync(second, target == RunTarget.Mixed ? Provider : Requester, 4 * GiB, disk);
                var run = await SubmitTensorAsync(TensorClient.Api, Definition(form, target), inputs);
                CheckQuote(run.Quote, 64);
                var ranks = new Assignment[2];
                for (int i = 0; i < ranks.Length; ++i)
                {
                    ranks[i] = await NextAsync(run.Id, first);
                    var stage = Present(ranks[i].Work.Subtask.ExecutionSpec?.Language);
                    Require(stage.Count == 2 && stage.DiskBytes <= disk * .8m,
                        $"Expected two ranks with {disk * .8m} bytes each, got {stage.Count} with {stage.DiskBytes} bytes.");
                }
                Require(ranks.Any(r => r.Connection == first) && ranks.Any(r => r.Connection == second));
                var reports = await RunAssignedDecodersAsync(run.Id, hub, decoder, ranks);
                Require(reports.All(r => r.Bytes < reference.Bytes && r.Positions == reference.Positions));
                var result = await TensorResultAsync(run, form.Outputs.Single().Name, target, 2);
                Require(result.GetString() == reference.Text);
                Console.WriteLine($"PASS {target} prompt only with limited disk uses a tensor split on two PCs.");
            }

            async Task PreferredAsync(HubConnection first, HubConnection second)
            {
                // Both PCs can now hold the full checkpoint. Honour an explicit preference for
                // two stages without requiring tensor parallelism or changing the context.
                await RegisterProviderAsync(first, Requester, 4 * GiB);
                await RegisterProviderAsync(second, Requester, 4 * GiB);
                const long ceiling = 256L << 20;
                var definition = Definition(form, RunTarget.Personal) with
                {
                    ContextTokens = 128,
                    Partitioning = new() { Enabled = true, RequestedStageCount = 2, TargetStageMemoryBytes = ceiling }
                };
                var run = await SubmitTensorAsync(TensorClient.Studio, definition, inputs);
                CheckQuote(run.Quote, 64);
                var (layers, reports) = await RunGroupAsync(run.Id, hub, decoder);
                Require(layers is [_, { FirstLayer: > 0 }] && layers.All(l => l.PeakBytes <= ceiling) &&
                    reports.All(r => r.Positions == reference.Positions));
                await using var scope = app.Services.CreateAsyncScope();
                var job = await TensorCheckpoint.AssignmentAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>(), run.Id, ct);
                Require(job.Workload.ContextTokens == 128 && job.MaxNewTokens == 1);
                var value = await TensorResultAsync(run, form.Outputs.Single().Name, RunTarget.Personal, 2);
                Require(value.GetString() == reference.Text);
                Console.WriteLine("PASS Studio retains the requested context and two personal stages.");
            }

            async Task<(string Text, int Positions, long Bytes)> GenerateAsync(ModelSignature model, TensorClient client,
                RunTarget target, HubConnection active)
            {
                var run = await SubmitTensorAsync(client, Definition(model, target), inputs);
                if (model.Source == "pipeline") CheckQuote(run.Quote, 64);
                var assignment = await NextAsync(run.Id, active);
                var stage = Present(assignment.Work.Subtask.ExecutionSpec?.Language);
                Require(assignment.Connection == active && stage.Count == 1 && stage.PeakBytes <= 4 * GiB * .8m);
                var report = (await RunAssignedDecodersAsync(run.Id, hub, decoder, [assignment])).Single();
                var result = await TensorResultAsync(run, form.Outputs.Single().Name, target, 1);
                var prediction = Present(result.GetString());
                Require(!string.IsNullOrWhiteSpace(prediction));
                return (prediction, report.Positions, report.Bytes);
            }

            async Task FallbackAsync()
            {
                // A saved pipeline can specify a context outside the native decoder's limits.
                var definition = Definition(form, RunTarget.Network) with
                {
                    ContextTokens = decoder.Config.MaxPositionEmbeddings + 1
                };
                var run = await SubmitTensorAsync(TensorClient.Api, definition, inputs);
                await PipelineAsync(run, "text-generation", inputs, null);
                Console.WriteLine("PASS incompatible decoder options retain the text pipeline.");
            }

            async Task<string> PipelineAsync(TensorRun run, string pipeline, Dictionary<string, JsonElement> values, byte[]? image)
            {
                var assignment = await NextAsync(run.Id);
                Require(assignment.Work.Subtask.ExecutionSpec?.Language == null);
                var job = Present(JsonSerializer.Deserialize<PipelineParameters>(assignment.Work.Subtask.ParametersJson,
                    JsonSerializerOptions.Web));
                CheckQuote(run.Quote, image == null ? 64 : job.Pipeline.Limits?.MediaPromptTokens ?? 0,
                    Present(values["prompt"].GetString()).Length);
                var model = new Checkpoint("optional", catalog.Repository, catalog.Revision, pipeline, true);
                await RunStageAsync(assignment, model, catalog.ForTask(pipeline, 1), source, image, values,
                    image == null ? null : "image", 1, 0, 1);
                var result = await TensorResultAsync(run, form.Outputs.Single().Name, RunTarget.Network, 1);
                string prediction = Present(result.GetString());
                Require(!string.IsNullOrWhiteSpace(prediction));
                return prediction;
            }
        }
    }
}
#endif
