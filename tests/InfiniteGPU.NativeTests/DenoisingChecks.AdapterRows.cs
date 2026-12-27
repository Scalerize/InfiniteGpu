using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

internal static partial class DenoisingChecks
{
    private sealed class AdapterFixture : SyntheticCheckpoint
    {
        internal void Write(string folder)
        {
            foreach (var (source, target) in new[]
            {
                ("blocks.0.", "transformer_blocks.0."),
                ("token_refiner.blocks.0.", "token_refiner.refiner_blocks.0.")
            })
            {
                foreach (string part in new[] { "q", "k", "v" })
                    Add("transformer." + target + "attn.to_" + part + ".weight", 8, 12);
                Add("transformer." + target + "attn.to_out.0.weight", 12, 8);
                Add("transformer." + target + "ff.net.0.proj.weight", 30, 12);
                Add("transformer." + target + "ff.net.2.weight", 12, 15);
                Factors("attn.qkv_proj", 24, 12, 3);
                Factors("attn.out_proj", 12, 8, 4);
                Factors("mlp.fc1", 30, 12, 5);
                Factors("mlp.fc2", 12, 15, 2);
                void Factors(string key, int rows, int columns, int rank)
                {
                    string prefix = "transformer.adapter.diffusion_model." + source + key;
                    Add(prefix + ".lora_A.weight", rank, columns);
                    Add(prefix + ".lora_B.weight", rows, rank);
                    Add(prefix + ".alpha", 1);
                }
            }
            Save(folder, "{}");
        }
    }

    private static async Task AdapterRowsAsync(CancellationToken ct)
    {
        AdapterContract();
        ExpertAliases();
        long before = Tensor.TotalCount;
        var root = Directory.CreateTempSubdirectory("InfiniteGPU-AdapterRows-");
        try
        {
            using var inference = inference_mode();
            using var scope = NewDisposeScope();
            new AdapterFixture().Write(root.FullName);
            var archive = new SafeTensorArchive(root.FullName);
            var choice = new PipelineAdapter(VideoSelection, "choices/a.safetensors", "alphaOverRank", -.625);
            var parts = archive.Tensors.Where(w => w.Name.StartsWith("transformer.adapter.", StringComparison.Ordinal))
                .Select(w => w with { Name = w.Name["transformer.adapter.".Length..] }).ToArray();
            var inferred = PackedProjections.Infer(new(choice.File, "", choice.Scaling), parts);
            if (inferred.Prefix != "diffusion_model." || inferred.Projections?.Length != 8 ||
                inferred.Projections.Count(p => p.Targets.Length == 3) != 2 ||
                inferred.Projections.Count(p => p.Chunks is [1, 0]) != 2 ||
                PackedProjections.Infer(new(choice.File, "", choice.Scaling), parts[1..]).Projections != null)
                throw new InvalidDataException("A packed projection layout was not proved from its factors.");
            var factors = LowRankProjection.Bind(archive.Tensors, choice);
            if (factors.Count != 12) throw new InvalidDataException("Incomplete low-rank stage.");
            foreach (var invalid in new PipelineAdapter?[] { null, choice with { Alpha = 2 }, choice with { Scaling = "baked" } })
                await ExpectFailureAsync(() =>
                {
                    _ = LowRankProjection.Bind(archive.Tensors, invalid);
                    return Task.CompletedTask;
                });

            using var random = new Generator(3921, CPU);
            using var plain = new ModelWeights(archive, ct, "transformer.");
            var x = randn([1, 7, 12], generator: random);
            const string attention = "transformer_blocks.0.attn.to_";
            const string feed = "transformer_blocks.0.ff.net.0.proj";
            var original = plain.Linear(x, feed);
            foreach (var threshold in new[] { 0L, 200L, ProjectionTiles.All })
            {
                using var pass = NewDisposeScope();
                using var adapted = new ModelWeights(archive, ct, "transformer.", streamFromBytes: threshold, extendedStreaming: true);
                adapted.BindAdapter(choice, 3);
                var (q, k, v) = adapted.Triple(x, attention + "q", attention + "k", attention + "v");
                var qkv = Update("attn.qkv_proj").chunk(3);
                Check(q, attention + "q", qkv[0]);
                Check(k, attention + "k", qkv[1]);
                Check(v, attention + "v", qkv[2]);
                var first = Update("mlp.fc1").chunk(2);
                var reordered = cat([first[1], first[0]], 0);
                Check(adapted.Linear(x, feed), feed, reordered);
                var merged = plain[feed + ".weight"] + reordered;
                var slice = nn.functional.linear(x, merged.narrow(0, 12, 9));
                if (!adapted.ProjectRows(x, feed, 12, 9).allclose(slice, 1e-5, 1e-6))
                    throw new InvalidDataException("A streamed delta lost the swapped row boundary.");
                float[] mixture = [.25f, .5f, .25f];
                var combined = merged.narrow(0, 8, 6) * mixture[0] + merged.narrow(0, 14, 6) * mixture[1] +
                    merged.narrow(0, 20, 6) * mixture[2];
                if (!adapted.ProjectMixture(x, feed, 8, 6, mixture)
                    .allclose(nn.functional.linear(x, combined), 1e-5, 1e-6))
                    throw new InvalidDataException("Prediction head mixing ignored an active low-rank projection.");
                if (!plain.Linear(x, feed).allclose(original, 0, 0))
                    throw new InvalidDataException("An adapter modified the shared base.");

                Tensor Update(string key)
                {
                    string prefix = "adapter.diffusion_model.blocks.0." + key;
                    var a = plain[prefix + ".lora_A.weight"];
                    var b = plain[prefix + ".lora_B.weight"];
                    return b.matmul(a) * ((float)choice.Scale * plain[prefix + ".alpha"].item<float>() / a.size(0));
                }
                void Check(Tensor actual, string key, Tensor delta)
                {
                    var expected = nn.functional.linear(x, plain[key + ".weight"] + delta);
                    if (!actual.allclose(expected, 1e-5, 1e-6))
                        throw new InvalidDataException("Low-rank row calculations differ from a merged model.");
                }
            }
        }
        finally { root.Delete(true); }
        if (Tensor.TotalCount != before) throw new InvalidDataException("A staged adapter leaked a tensor.");
        Console.WriteLine("PASS low-rank shape proof, Q/K/V rows, gate order, mixed streaming and immutable base.");
    }
}
