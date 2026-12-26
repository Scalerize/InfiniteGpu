using System.Text.Json;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Transformer;
using static TorchSharp.torch;

/// <summary>Exercise the actual stage protocol, separate compact archives, rolling caches and bounded projections.</summary>
internal static class HybridTextChecks
{
    internal static async Task RunAsync()
    {
        set_num_threads(1);
        long baseline = Tensor.TotalCount;
        foreach (bool tied in new[] { true, false })
        foreach (bool compressed in new[] { false, true })
        {
            var root = Directory.CreateTempSubdirectory("InfiniteGPU-HybridText-");
            try
            {
                WriteFixture(root.FullName, tied, compressed);
                await CheckAsync(root, tied, compressed);
            }
            finally { root.Delete(true); }
        }
        Require(Tensor.TotalCount == baseline, "Retained hybrid text tensors.");
    }

    private static async Task CheckAsync(DirectoryInfo root, bool tied, bool compressed)
    {
        var config = DecoderConfig.Read(root.FullName);
        var shape = config.Shape;
        var tower = shape.Hybrid ?? throw new InvalidDataException("Text tower was not recognized.");
        var archive = new SafeTensorArchive(root.FullName);
        Require(shape.Tied == tied && tower.Compressed == compressed && tower.Geometry.Operators == "cfcs",
            "Incorrect architecture or weight encoding.");
        using var hub = new HubClient(new RepositoryFixture(root.FullName));
        var revision = await hub.ResolveAsync(RepositoryFixture.Repository, RepositoryFixture.Revision, default);
        Require(revision.Config.Shape == shape, "Hub and offline hybrid binding differ.");
        var ordinary = await Run([new(0, 4)], 10, false, false);
        var split = await Run([new(0, 1), new(1, 2), new(3, 1)], 3, tied, false);
        LayerRange[] individual = [new(0, 1), new(1, 1), new(2, 1), new(3, 1)];
        var token = await Run(individual, 1, tied, true);
        var tiled = await Run([new(0, 2), new(2, 2)], 4, false, true);
        var paged = await Run(individual, 4, tied, true, 2);
        var mixed = await Run([new(0, 4)], 3, false, true, 5);
        double maximum = new[] { split, token, tiled, paged, mixed }.Max(result =>
        {
            Require(ordinary.Length == 8 && result.Length == ordinary.Length, "Incomplete batch.");
            return result.Zip(ordinary).Max(pair =>
            {
                Require(pair.First.Id == pair.Second.Id, "Decoder token changed after a layer or prompt cut.");
                return Math.Abs(pair.First.Score - pair.Second.Score);
            });
        });
        Require(maximum <= 1e-4, "Projected score changed after partitioning.");
        Console.WriteLine($"PASS hybrid decoder tied={tied} compressed={compressed} 1/2/3/4 stages, 10/4/3/1-token chunks, " +
            $"two sequences, RAM and paged, score error {maximum:E3}");

        async Task<PredictedToken[]> Run(LayerRange[] ranges, int chunk, bool reuse, bool stream, int page = 0)
        {
            var work = new Workload(16, chunk, ConcurrentSequences: 2, InferenceOnly: true, ReturnToEmbedding: reuse)
            { StreamWeights = stream, AttentionPageTokens = page };
            var stages = new List<IDecoderStage>();
            var names = new HashSet<string>();
            long state = 0;
            try
            {
                foreach (var range in ranges)
                {
                    var path = root.CreateSubdirectory($"{chunk}_{range.Start}_{page}").FullName;
                    var definition = new StageDefinition(config, work, range);
                    var wire = JsonSerializer.SerializeToUtf8Bytes(definition);
                    var lease = JsonSerializer.Deserialize<StageDefinition>(wire)!;
                    Require(lease.Config.Shape == shape, "Decoder shape changed across the lease.");
                    var manifest = await hub.ReadManifestAsync(revision, lease, default);
                    await SafeTensorArchive.StageAsync(archive, lease, path, default);
                    var assigned = new SafeTensorArchive(path);
                    long bytes = assigned.Tensors.Sum(t => t.Length);
                    Require(bytes == PipelinePlanner.StoredBytes(shape, work, range) &&
                        bytes == manifest.Weights.Sum(t => t.Slice.Length), "Wrong physical tensor budget.");
                    foreach (var t in assigned.Tensors)
                        Require(names.Add(t.Name) || tied && !reuse && t.Name.StartsWith(tower.Tokens, StringComparison.Ordinal),
                            "Duplicate assignment for an unrelated tensor.");
                    state += AttentionLayout.For(shape, range).StateBytes(shape, work) + PipelinePlanner.AttentionFileBytes(shape, work, range);
                    stages.Add(new DecoderStage(lease, assigned, lease.PeakBytes));
                }
                Require(names.Count == archive.Tensors.Count, "Unassigned decoder weight.");
                long cache = 2L * (3 - 1) * 16 + 2L * (16 + 3) * 8;
                Require(state == cache * 2 * sizeof(float), "The cache did not follow each operator's receptive field.");
                await using var pipeline = new DecoderPipeline(stages);
                stages.Clear();
                var results = new List<BatchToken>();
                int[][] prompts = [[1, 9, 2, 4, 17, 7, 3, 5, 6, 8], [5, 6, 9, 8, 7, 2]];
                await foreach (var item in pipeline.GenerateBatchAsync(prompts, 4)) results.Add(item);
                return results.OrderBy(item => item.Sequence).ThenBy(item => item.Position).Select(item => item.Token).ToArray();
            }
            finally
            {
                foreach (var stage in stages) await stage.DisposeAsync();
            }
        }
    }

    internal static void WriteTokenizer(string path)
    {
        var vocab = Enumerable.Range(0, 32).ToDictionary(i => i == 0 ? "[UNK]" : $"v{i}", i => i);
        File.WriteAllBytes(Path.Combine(path, "tokenizer.json"), JsonSerializer.SerializeToUtf8Bytes(new
        {
            version = "1.0", pre_tokenizer = new { type = "Whitespace" },
            model = new { type = "WordLevel", unk_token = "[UNK]", vocab }
        }));
    }

    internal static void WriteFixture(string path, bool tied, bool compressed, string? tower = null, bool bfloat16 = false,
        bool singleLayer = false)
    {
        string prefix = tower ?? (tied ? "renamed.text_core." : "custom.");
        var description = new
        {
            model_type = "unrelated_name", hidden_size = 16, intermediate_size = 32, num_hidden_layers = singleLayer ? 1 : 4,
            num_attention_heads = 4, num_key_value_heads = 2, head_dim = 4, max_position_embeddings = 128,
            layer_types = singleLayer ? ["full_attention"] : new[] { "conv", "full_attention", "conv", "sliding_attention" },
            sliding_window = 3, conv_L_cache = 3, conv_bias = !tied, use_sandwich_norm = tied,
            vocab_size = 32, tie_word_embeddings = tied, norm_eps = 1e-5,
            rope_parameters = new
            {
                full_attention = new { rope_type = "default", rope_theta = 10000, partial_rotary_factor = .5 },
                sliding_attention = new { rope_type = "default", rope_theta = 1000, partial_rotary_factor = 1.0 }
            }
        };
        var text = JsonSerializer.SerializeToElement(description);
        var shape = HybridGeometry.Read(text) with { Gated = tied };
        File.WriteAllBytes(Path.Combine(path, "config.json"), tied
            ? JsonSerializer.SerializeToUtf8Bytes(new { text_config = text }) : JsonSerializer.SerializeToUtf8Bytes(text));
        WriteTokenizer(path);
        var tensors = new List<TensorShape> { new(prefix + "embed_tokens.weight", [32, 16]) };
        for (int i = 0; i < shape.Layers; ++i)
            tensors.AddRange(WeightLayout.HybridBlock(shape, prefix + $"layers.{i}.", i));
        tensors.Add(new(prefix + "embedding_norm.weight", [16]));
        if (!tied) tensors.Add(new("lm_head.weight", [32, 16]));

        using var scope = NewDisposeScope();
        using var generator = new Generator(87, CPU);
        var slices = new List<WeightSlice>();
        var payloads = new List<byte[]>();
        foreach (var tensor in tensors)
        {
            bool scaled = compressed && (tensor.Name.EndsWith("feed_forward.w1.weight", StringComparison.Ordinal) ||
                tensor.Name.EndsWith("embed_tokens.weight", StringComparison.Ordinal));
            var format = scaled ? ProjectionStorage.NvFp4Vector : bfloat16 || tensor.Dimensions.Length == 2
                ? ProjectionStorage.BFloat : ProjectionStorage.Float;
            foreach (var item in WeightLayout.HybridPhysical(tensor, format))
            {
                byte[] bytes = item.StorageType switch
                {
                    "F8_E4M3" => Enumerable.Repeat((byte)0x38, (int)item.Elements).ToArray(),
                    "U8" => randint(0, 256, item.Dimensions, generator: generator, dtype: ScalarType.Byte).bytes.ToArray(),
                    "F32" when item.Name.EndsWith("_scale_2", StringComparison.Ordinal) => BitConverter.GetBytes(.03f),
                    _ => randn(item.Dimensions, generator: generator).mul_(.1f)
                        .add_(item.Name.Contains("norm.weight", StringComparison.Ordinal) ? 1f : 0f)
                        .to_type(format == ProjectionStorage.BFloat ? ScalarType.BFloat16 : ScalarType.Float32).bytes.ToArray()
                };
                slices.Add(new(item.Name, "", 0, bytes.Length, item.StorageType!, item.Dimensions));
                payloads.Add(bytes);
            }
        }
        using var file = File.Create(Path.Combine(path, "model.safetensors"));
        file.Write(HubClient.CompactHeader(slices));
        foreach (var payload in payloads) file.Write(payload);
    }

    private static void Require(bool ok, string error)
    {
        if (!ok) throw new InvalidDataException(error);
    }
}
