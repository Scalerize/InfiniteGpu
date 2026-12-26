#if DISPATCH_REAL_PIPELINES
using System.Runtime.Versioning;
using System.Text.Json;
using InfiniteGPU.Backend.Features.Templates.Infrastructure;
using InfiniteGPU.Compute.Hub;
using Microsoft.AspNetCore.SignalR.Client;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private sealed partial class FileScenarios
    {
        [SupportedOSPlatform("windows")]
        internal async Task TensorLanguageAsync(long fullBytes)
        {
            var hub = app.Services.GetRequiredService<HubClient>();
            var catalog = await hub.InspectAsync(RepositoryFixture.Repository, RepositoryFixture.Revision, ct);
            app.Services.GetRequiredService<PipelineMetadataCache>().Remember(catalog.Repository, catalog.Revision, catalog);
            var decoder = Present(catalog.Decoder);
            var response = await PostAsync(_general, "/v1/models/inspect", 200, new
            {
                model = catalog.Repository, revision = catalog.Revision, pipeline = "text-generation", source = "huggingface"
            });
            var signature = Present(response.Deserialize<ModelSignature>(JsonSerializerOptions.Web));
            Require(signature.Source == "language" && decoder.Config.NumHiddenLayers == 1);
            Dictionary<string, JsonElement> inputs = new()
            {
                ["prompt"] = JsonSerializer.SerializeToElement("v1 v9 v4 v21 v5")
            };
            string reference = await GenerateAsync(TensorClient.Studio, RunTarget.Network, 1);
            // Both PCs have room for a partial checkpoint and the tokenizer,
            // but neither can cache the full layer after the safety margin.
            const long disk = 256L << 10;
            Require(fullBytes > disk * .8m);
            await CompareTargetsAsync(CompareAsync, connection => connection.InvokeAsync("ReportCapacity",
                new AvailableCapacityDto(16 * GiB, 0, disk, 90, 40, 25), ct));

            async Task CompareAsync(RunTarget target)
            {
                foreach (var client in Enum.GetValues<TensorClient>())
                {
                    var result = await GenerateAsync(client, target, 2);
                    Require(result == reference);
                    Console.WriteLine($"PASS {client} {target} automatic single-layer split on two processes, identical prediction.");
                }
            }

            async Task<string> GenerateAsync(TensorClient client, RunTarget target, int count)
            {
                var definition = new TemplateDefinition(signature.Source, signature.Model, signature.Inputs, signature.Outputs,
                    signature.Revision, signature.Pipeline, MaxNewTokens: 4, ContextTokens: 128,
                    Precision: "float32", Target: target);
                var run = await SubmitTensorAsync(client, definition, inputs);
                var workers = new Assignment[count];
                for (int i = 0; i < count; ++i)
                {
                    workers[i] = await NextAsync(run.Id);
                    var stage = Present(workers[i].Work.Subtask.ExecutionSpec?.Language);
                    Require(stage.Count == count && (count == 1 || stage.DiskBytes <= disk * .8m),
                        $"Expected {count} ranks for {client} {target}, received {stage.Count}, {stage.DiskBytes} bytes.");
                }
                Require(workers.Any(w => w.Connection == worker) == (target != RunTarget.Personal));
                var reports = await RunAssignedDecodersAsync(run.Id, hub, decoder, workers);
                Require(reports.All(r => r.Positions == 8 && (count == 1 || r.Bytes < fullBytes)));
                var value = await TensorResultAsync(run, signature.Outputs.Single().Name, target, count);
                var text = Present(value.GetString());
                Require(!string.IsNullOrWhiteSpace(text));
                return text;
            }
        }
    }
}
#endif
