using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Text;
using static TorchSharp.torch;

internal static class RelativeEncoderChecks
{
    private const string Distance = "attention.self.distance_embedding.weight";
    private const string Absolute = "embeddings.position_embeddings.weight";
    private const int Capacity = 4096;

    internal static void Verify()
    {
        using var mode = inference_mode();
        foreach (string scheme in new[] { "relative_key", "relative_key_query" })
        {
            var temp = Directory.CreateTempSubdirectory("InfiniteGPU-Distances-");
            try
            {
                using var scope = NewDisposeScope();
                string path = temp.FullName;
                var description = new Fixture().Write(path, scheme);
                var original = new SafeTensorArchive(path);
                var schema = TensorSchema.Bind(description, original.Tensors);
                File.WriteAllBytes(Path.Combine(path, "config.json"), schema.ResolvedConfig!);
                var config = Configuration.Read<EncoderConfiguration>(path);
                if (config.MaxPositionEmbeddings != Capacity || config.Layers != 2 || config.Start != 0 ||
                    config.Start != schema.Network.TextEncoder!.PositionOffset || !config.Roberta)
                    throw new InvalidDataException("The selected context does not match the distance tables.");
                var reference = Run(config, path, new(0, 4), null, 64, false);
                LayerRange[] ranges = [new(0, 1), new(1, 1), new(2, 2)];
                double maximum = 0;
                foreach (var range in ranges)
                {
                    string stage = temp.CreateSubdirectory(range.Start.ToString()).FullName;
                    LocalCheckpoint.Materialize(original, schema.Network, range, path, stage);
                }
                foreach (int tile in new[] { 1, 5, 13 })
                {
                    Tensor? hidden = null;
                    foreach (var range in ranges)
                        hidden = Run(config, Path.Combine(path, range.Start.ToString()), range, hidden, tile, true);
                    maximum = Math.Max(maximum, (reference - hidden!).abs().max().item<float>());
                    if (!(maximum < .00001)) throw new InvalidDataException("Relative distances differ after stage split.");
                }
                Console.WriteLine($"PASS {scheme}, full and 3 stages, tiles 1/5/13, no full table read, Δmax={maximum:E2}.");
            }
            finally { temp.Delete(true); }
        }
    }

    private static Tensor Run(EncoderConfiguration config, string path, LayerRange layers, Tensor? hidden, int tile, bool stream)
    {
        using var scope = NewDisposeScope();
        var archive = new SafeTensorArchive(path);
        if (stream && archive.Tensors.Any(t => t.Name.EndsWith(Absolute, StringComparison.Ordinal)))
            throw new InvalidDataException("The unused absolute table was transferred.");
        var reads = new List<WeightSlice>();
        using var weights = new ModelWeights(archive, default, streamFromBytes: stream ? ProjectionTiles.All : 0)
            { ObserveRead = reads.Add };
        var limits = new PipelineRuntimeLimits { PrefillChunkTokens = tile };
        var job = new PipelineJob("test/checkpoint", "", "feature-extraction", 0, [], [], 1, PipelineBundle.Runtime, limits);
        var stage = new StageContext(path, path, weights, new(job, []), limits, default);
        var model = new EncoderModel(stage, config);
        long[] ids = [2, 7, 0, 1, 15, 8, 2, 4, 6, 25, 27, 21, 19];
        var current = hidden ?? model.Embed(new(0, ids, new long[ids.Length], 0, ids.Length));
        for (int layer = 0; layer < config.Layers; layer++)
            if (layer + 1 >= layers.Start && layer + 1 < layers.Start + layers.Count)
                current = model.Encode(current, layer, null);
        if (reads.Count(t => t.Name.EndsWith(Distance, StringComparison.Ordinal)) != (stream ? 0 : config.Layers) ||
            reads.Any(t => t.Name.EndsWith(Absolute, StringComparison.Ordinal)))
            throw new InvalidDataException("A position table was loaded unnecessarily.");
        return current.MoveToOuterDisposeScope();
    }

    private sealed class Fixture : SyntheticCheckpoint
    {
        internal JsonElement Write(string path, string scheme)
        {
            const string root = "renamed.";
            Add(root + "embeddings.word_embeddings.weight", 32, 24);
            Add(root + Absolute, Capacity, 24);
            Norm(root + "embeddings.LayerNorm", 24);
            for (int i = 0; i < 2; i++)
            {
                string layer = root + $"encoder.layer.{i}.";
                foreach (string key in new[] { "query", "key", "value" })
                    Linear(layer + "attention.self." + key, 24, 24);
                Add(layer + Distance, 2 * Capacity - 1, 8);
                Linear(layer + "attention.output.dense", 24, 24);
                Norm(layer + "attention.output.LayerNorm", 24);
                Linear(layer + "intermediate.dense", 40, 24);
                Linear(layer + "output.dense", 24, 40);
                Norm(layer + "output.LayerNorm", 24);
            }
            var config = JsonSerializer.SerializeToElement(new { num_attention_heads = 3, position_embedding_type = scheme,
                model_type = "roberta", pad_token_id = 1 });
            Save(path, config.GetRawText());
            return config;
        }
    }
}
