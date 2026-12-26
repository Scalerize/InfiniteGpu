#if DISPATCH_REAL_PIPELINES
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;
using InfiniteGPU.Backend.Features.Templates.Infrastructure;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using Microsoft.AspNetCore.SignalR.Client;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private sealed partial class FileScenarios
    {
        private const int EncoderWidth = 1280;

        [SupportedOSPlatform("windows")]
        internal async Task TensorBertAsync()
        {
            var root = Directory.CreateTempSubdirectory("InfiniteGPU-TensorBert-");
            try
            {
                WriteBert(root);
                using var hub = new HubClient(new RepositoryFixture(root.FullName));
                _fixtureHub = hub;
                var bundle = await hub.MeasureAsync(await hub.InspectAsync(RepositoryFixture.Repository,
                    RepositoryFixture.Revision, ct), new(), ct);
                app.Services.GetRequiredService<PipelineMetadataCache>().Remember(bundle.Repository, bundle.Revision, bundle);
                const string task = "feature-extraction";
                var model = new Checkpoint("tensor-bert", bundle.Repository, bundle.Revision, task, true);
                var lookup = new { model = model.Repository, revision = model.Revision, source = "pipeline", pipeline = task };
                var response = await PostAsync(_general, "/v1/models/inspect", 200, lookup);
                var signature = Present(response.Deserialize<ModelSignature>(JsonSerializerOptions.Web));
                Require(signature.ModelBytes == bundle.Bytes && signature.Pipeline == task);
                bundle = bundle.ForTask(task, 16);
                Dictionary<string, JsonElement> inputs = new()
                {
                    ["text"] = JsonSerializer.SerializeToElement("red green blue red green")
                };
                var reference = await RunAsync(TensorClient.Api, RunTarget.Network, false);
                // Submit while no provider is present. The only returning PC cannot
                // hold a complete block. Its first grant must already have been resized.
                await worker.StopAsync(ct);
                var resized = await RunAsync(TensorClient.Api, RunTarget.Network, true, offline: true);
                Require(reference.Zip(resized, (a, b) => Math.Abs(a - b)).Max() < 1e-5);
                Console.WriteLine("PASS BERT queued offline, first grant resized, one PC and unchanged output.");
                // After the configured 80% safety factor and fixed reservations, each machine
                // has 24 MiB for weights/workspace and 20 MiB for its private checkpoint.
                await CompareTargetsAsync(CompareAsync, LimitAsync);

                Task LimitAsync(HubConnection connection) => connection.InvokeAsync("ReportCapacity",
                    new AvailableCapacityDto(350L << 20, 0, 145L << 20, 90, 40, 25), ct);

                async Task CompareAsync(RunTarget target)
                {
                    foreach (var client in Enum.GetValues<TensorClient>())
                    {
                        var actual = await RunAsync(client, target, true);
                        var error = reference.Zip(actual, (a, b) => Math.Abs(a - b)).Max();
                        Require(error < 1e-5);
                        Console.WriteLine($"PASS {client} {target} BERT, {actual.Length} features, maximum difference {error:G8}.");
                    }
                }

                async Task<float[]> RunAsync(TensorClient client, RunTarget target, bool limited, bool offline = false)
                {
                    var definition = new TemplateDefinition("pipeline", signature.Model, signature.Inputs, signature.Outputs,
                        signature.Revision, task, MaxNewTokens: 16, Target: target);
                    var run = await SubmitTensorAsync(client, definition, inputs);
                    if (offline)
                    {
                        await worker.StartAsync(ct);
                        await RegisterProviderAsync(worker, Provider, 350L << 20, 145L << 20);
                    }
                    int count = 1, transfers = _directTransfers, uploads = _activationUploads;
                    var workers = new HashSet<HubConnection>();
                    for (int i = 0; i < count; ++i)
                    {
                        var assignment = await NextAsync(run.Id);
                        workers.Add(assignment.Connection);
                        var job = Present(JsonSerializer.Deserialize<PipelineParameters>(
                            assignment.Work.Subtask.ParametersJson, JsonSerializerOptions.Web));
                        if (i == 0 && limited)
                        {
                            var plan = Present(job.Partition);
                            count = plan.Stages.Length;
                            if (offline) Console.WriteLine("Returning provider stages " + string.Join(", ",
                                plan.Stages.Select(s => $"{s.First}+{s.Count} RAM {s.MemoryBytes >> 20} MiB disk {s.DownloadBytes >> 20} MiB " +
                                    (s.Tensor == null ? "whole" : s.Tensor.Attention ? "attention" : "FFN"))));
                            Require(plan.ValidateStages() == 3 && plan.Stages.Count(s => s.Tensor?.Attention == true) >= 2 &&
                                plan.Stages.Count(s => s.Tensor?.Attention == false) >= 2);
                            Require(plan.Stages.All(s => s.MemoryBytes <= (280L << 20) && s.DownloadBytes <= (20L << 20)));
                            Console.WriteLine($"{target} automatically selected {count} stages for {bundle.Bytes} bytes.");
                        }
                        var result = await RunStageAsync(assignment, model, bundle, root, null, inputs, null, count, i, 1);
                        if (limited) Require(result.Timing.CheckpointBytes < (21L << 20));
                    }
                    if (limited)
                    {
                        int direct = _directTransfers - transfers, stored = _activationUploads - uploads;
                        Console.WriteLine($"{workers.Count} workers, {direct} direct transfers, {stored} stored activations.");
                        // Under load a peer can miss the connection window. Verify each
                        // activation was delivered exactly once, including a storage fallback.
                        Require(workers.Count == (offline ? 1 : 2) && (offline || direct > 0) && direct + stored == count - 1);
                        Require(workers.Contains(worker) == (target != RunTarget.Personal));
                    }
                    var value = await TensorResultAsync(run, signature.Outputs.Single().Name, target, count);
                    var vector = Present(value.Deserialize<float[]>());
                    Require(vector.Length == EncoderWidth && Math.Abs(vector.Sum(x => x * x) - 1) < .0001);
                    return vector;
                }
            }
            finally { root.Delete(true); }
        }

        // A single BERT layer larger than either worker's capacity, with a parameter-free
        // terminal pooling block. Only the repository HTTP transport is simulated.
        private static void WriteBert(DirectoryInfo root)
        {
            const int width = EncoderWidth, ffn = 4 * width, positions = 32;
            const string file = "model.safetensors", prefix = "bert.encoder.layer.0.";
            string[] vocabulary = ["[PAD]", "[UNK]", "[CLS]", "[SEP]", "[MASK]", "red", "green", "blue"];
            Write("config.json", new
            {
                model_type = "bert", num_hidden_layers = 1, hidden_size = width, intermediate_size = ffn,
                num_attention_heads = 20, max_position_embeddings = positions, vocab_size = vocabulary.Length,
                type_vocab_size = 2, pad_token_id = 0, layer_norm_eps = 1e-5, hidden_act = "gelu"
            });
            Write("tokenizer.json", new
            {
                version = "1.0", pre_tokenizer = new { type = "Whitespace" },
                post_processor = new { type = "BertProcessing", sep = new object[] { "[SEP]", 3 },
                    cls = new object[] { "[CLS]", 2 } },
                model = new { type = "WordLevel", unk_token = "[UNK]",
                    vocab = vocabulary.Select((word, i) => (word, i)).ToDictionary(x => x.word, x => x.i) }
            });
            var weights = new List<WeightSlice>();
            Add("bert.embeddings.word_embeddings.weight", vocabulary.Length, width);
            Add("bert.embeddings.token_type_embeddings.weight", 2, width);
            Add("bert.embeddings.position_embeddings.weight", positions, width);
            Norm("bert.embeddings.LayerNorm");
            foreach (var name in new[] { "attention.self.query", "attention.self.key", "attention.self.value", "attention.output.dense" })
                Dense(name, width, width);
            Norm(prefix + "attention.output.LayerNorm");
            Dense("intermediate.dense", ffn, width);
            Dense("output.dense", width, ffn);
            Norm(prefix + "output.LayerNorm");
            using var output = File.Create(Path.Combine(root.FullName, file));
            output.Write(HubClient.CompactHeader(weights));
            var random = new Random(20721);
            var tile = new float[16384];
            foreach (var weight in weights)
            {
                float add = weight.Name.EndsWith("LayerNorm.weight", StringComparison.Ordinal) ? 1f : 0f;
                for (long left = weight.Length / sizeof(float); left > 0; left -= tile.Length)
                {
                    var row = tile.AsSpan(0, (int)Math.Min(left, tile.Length));
                    for (int i = 0; i < row.Length; ++i) row[i] = add + .04f * (random.NextSingle() - .5f);
                    output.Write(MemoryMarshal.AsBytes(row));
                }
            }

            void Write(string name, object value) => File.WriteAllBytes(Path.Combine(root.FullName, name),
                JsonSerializer.SerializeToUtf8Bytes(value));
            void Add(string name, params long[] dimensions) => weights.Add(new WeightSlice(name, file, 0,
                dimensions.Aggregate((long)sizeof(float), (size, d) => size * d), "F32", dimensions));
            void Norm(string name)
            {
                Add(name + ".weight", width);
                Add(name + ".bias", width);
            }
            void Dense(string name, int rows, int columns)
            {
                Add(prefix + name + ".weight", rows, columns);
                Add(prefix + name + ".bias", rows);
            }
        }
    }
}
#endif
