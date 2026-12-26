using InfiniteGPU.Compute.Models;
using InfiniteGPU.Pipelines.Diffusion;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

internal sealed partial class ImageClassificationFixture
{
    internal WanTransformerConfig VideoDiffusion(string path)
    {
        const int channels = 24;
        const string embed = "transformer.condition_embedder.";
        Add("transformer.patch_embedding.weight", channels, 3, 1, 2, 1);
        Add("transformer.patch_embedding.bias", channels);
        Linear(embed + "text_embedder.linear_1", channels, 13);
        Linear(embed + "text_embedder.linear_2", channels, channels);
        Linear(embed + "time_embedder.linear_1", channels, 12);
        Linear(embed + "time_embedder.linear_2", channels, channels);
        Linear(embed + "time_proj", channels * 6, channels);
        for (int i = 0; i < 2; i++)
        {
            string root = $"transformer.blocks.{i}.";
            foreach (string op in new[] { "attn1.", "attn2." })
            {
                foreach (string name in new[] { "to_q", "to_k", "to_v", "to_out.0" })
                    Linear(root + op + name, channels, channels);
                Add(root + op + "norm_q.weight", channels);
                Add(root + op + "norm_k.weight", channels);
            }
            if (i == 1) Norm(root + "norm2", channels);
            Linear(root + "ffn.net.0.proj", 41, channels);
            Linear(root + "ffn.net.2", channels, 41);
            Add(root + "scale_shift_table", 1, 6, channels);
        }
        Add("transformer.scale_shift_table", 1, 2, channels);
        Linear("transformer.proj_out", 6, channels);
        Save(path, "{}");
        return new()
        {
            PatchSize = [1, 2, 1], NumAttentionHeads = 3, AttentionHeadDim = 8, InChannels = 3, OutChannels = 3,
            FreqDim = 12, NumLayers = 2, TextDim = 13
        };
    }
}

internal static partial class DenoisingChecks
{
    private static void ComparePredictions(CancellationToken ct)
    {
        var temp = Directory.CreateTempSubdirectory("InfiniteGPU-DiT-");
        try
        {
            using var scope = NewDisposeScope();
            using var inference = inference_mode();
            using var random = new Generator(392, CPU);
            var config = new ImageClassificationFixture().VideoDiffusion(temp.FullName);
            var archive = new SafeTensorArchive(temp.FullName);
            var latent = randn([1, 3, 3, 4, 5], generator: random);
            var prompt = randn([2, 9, 13], generator: random);
            foreach (bool image in new[] { true, false })
            foreach (int branches in new[] { 1, 2 })
            {
                using var comparison = NewDisposeScope();
                using var all = new ModelWeights(archive, ct, "transformer.");
                var context = prompt.narrow(0, 0, branches);
                var expected = Reference(all, config, latent, context, 917, image);
                float maximum = 0;
                foreach ((int tile, long threshold, bool extended) in new[]
                         { (64, 0L, false), (7, 0L, false), (3, 1L, false), (1, 1L, true) })
                {
                    using var attempt = NewDisposeScope();
                    using var weights = new ModelWeights(archive, ct, "transformer.", streamFromBytes: threshold,
                        extendedStreaming: extended);
                    var model = new WanTransformer(weights, config, ct, tile);
                    var text = model.Prompt(context);
                    var actual = model.Predict(latent, 917, text, image);
                    var repeat = model.Predict(latent, 917, text, image);
                    float error = (actual - expected).abs().max().item<float>();
                    if (!(error <= 1e-5f) || !actual.contiguous().bytes.SequenceEqual(repeat.contiguous().bytes))
                        throw new InvalidDataException($"Video prediction or reused attention changed, tile {tile}, error {error:E4}.");
                    maximum = Math.Max(maximum, error);
                }
                Console.WriteLine($"PASS dense vs tiled diffusion, image={image}, branches={branches}, max {maximum:E4}.");
            }
        }
        finally { temp.Delete(true); }
    }
}
