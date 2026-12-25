using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Contracts.Models;
using SkiaSharp;
using static InfiniteGPU.Compute.Models.TriplaneConfiguration;
using Entry = SpatialTensorArchive.Entry;
using Snapshot = RepositoryFixture.Snapshot;

internal static class TriplaneFixture
{
    internal static SpatialRepositoryFixture Create(DirectoryInfo work)
    {
        var main = new Snapshot("local/planes", new string('b', 40), work.CreateSubdirectory("field").FullName);
        var encoder = new Snapshot("local/context", new string('c', 40), work.CreateSubdirectory("vision").FullName);
        File.WriteAllText(Path.Combine(main.Directory, "config.yaml"), """
            cond_image_size: 6
            image_tokenizer:
              pretrained_model_name_or_path: "local/context"
            tokenizer:
              plane_size: 3
              num_channels: 8
            backbone:
              in_channels: ${tokenizer.num_channels}
              num_attention_heads: 2
              attention_head_dim: 4
              num_layers: 2
              cross_attention_dim: 8
              norm_num_groups: 2
            post_processor:
              in_channels: 8
              out_channels: 2
            decoder:
              in_channels: 6
              n_neurons: 4
              n_hidden_layers: 2
              activation: relu
            renderer:
              radius: 0.75
              feature_reduction: concat # Three perpendicular conditioning planes
              density_activation: relu
              density_bias: 0
              threshold: 1.53
              mesh_resolution: 15
            """);
        File.WriteAllText(Path.Combine(encoder.Directory, "config.json"), """
            {"model_type":"vit","image_size":4,"patch_size":2,"hidden_size":8,"num_hidden_layers":2,
             "num_attention_heads":2,"intermediate_size":16,"layer_norm_eps":1e-6}
            """);
        SpatialTensorArchive.Write(Path.Combine(main.Directory, "model.ckpt"), Entries());
        using var bitmap = new SKBitmap(9, 7, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        bitmap.Erase(new SKColor(191, 55, 22, 185));
        bitmap.SetPixel(0, 0, SKColors.Blue);
        using var file = File.Create(Path.Combine(work.FullName, "input.image"));
        if (!bitmap.Encode(file, SKEncodedImageFormat.Png, 100)) throw new IOException("Image encoding failed.");
        return new(main.Repository, main, [encoder], new PipelineRuntimeLimits
        {
            PinnedComponents = new() { [encoder.Repository] = $"{encoder.Repository}@{encoder.Revision}/config.json" },
            PrefillChunkTokens = 2, MaxImagePixels = 64, MaxActivationMiB = 1, MaxOutputMiB = 1
        });
    }

    private static Entry[] Entries()
    {
        var weights = new List<Entry>();
        var random = new Random(39);
        const string stem = Encoder + "embeddings.";
        Add(stem + "cls_token", [1, 1, 8]);
        Add(stem + "position_embeddings", [1, 5, 8]);
        Add(stem + "patch_embeddings.projection.weight", [8, 3, 2, 2]);
        Add(stem + "patch_embeddings.projection.bias", [8]);
        for (int i = 0; i < 2; ++i)
        {
            string layer = VisionLayers + i + ".";
            Norm(layer + "layernorm_before");
            Norm(layer + "layernorm_after");
            foreach (string key in new[] { "query", "key", "value" }) Linear(layer + "attention.attention." + key, 8, 8);
            Linear(layer + "attention.output.dense", 8, 8);
            Linear(layer + "intermediate.dense", 16, 8);
            Linear(layer + "output.dense", 8, 16);
        }
        Norm(Encoder + "layernorm");
        Add(Encoder + "pooler.dense.weight", [8, 8]);
        Add(Queries, [3, 8, 3, 3], i => i % 72 == 4 ? 1 : 0);
        Norm("backbone.norm");
        Linear("backbone.proj_in", 8, 8);
        for (int i = 0; i < 2; ++i)
        {
            string layer = Stack + i + ".";
            foreach (var key in new[] { "norm1", "norm2", "norm3" }) Norm(layer + key);
            foreach (var key in new[] { "attn1.", "attn2." })
            {
                foreach (var projection in new[] { "to_q", "to_k", "to_v" }) Linear(layer + key + projection, 8, 8, false);
                Linear(layer + key + "to_out.0", 8, 8);
            }
            Linear(layer + "ff.net.0.proj", 32, 8);
            Linear(layer + "ff.net.2", 8, 16);
        }
        Linear("backbone.proj_out", 8, 8);
        Add(Upsampler + ".weight", [8, 2, 2, 2], i => i is < 4 or >= 12 and < 16 ? 1 : 0);
        Add(Upsampler + ".bias", [2], _ => 0);
        Add(Decoder + "0.weight", [4, 6], i => i is 0 or 2 or 4 or 6 or 14 or 22 ? 1 : 0);
        Add(Decoder + "0.bias", [4], _ => 0);
        foreach (int i in new[] { 2, 4 })
        {
            Add(Decoder + i + ".weight", [4, 4], k => k % 5 == 0 ? 1 : 0);
            Add(Decoder + i + ".bias", [4], _ => 0);
        }
        return weights.ToArray();

        void Norm(string key)
        {
            Add(key + ".weight", [8], _ => 1);
            Add(key + ".bias", [8], _ => 0);
        }

        void Linear(string key, int output, int input, bool bias = true)
        {
            Add(key + ".weight", [output, input]);
            if (bias) Add(key + ".bias", [output]);
        }

        void Add(string name, long[] shape, Func<int, float>? value = null)
        {
            int length = checked((int)shape.Aggregate(1L, (n, extent) => n * extent));
            var values = new float[length];
            for (int i = 0; i < length; ++i) values[i] = value?.Invoke(i) ?? .08f * (random.NextSingle() - .5f);
            var bytes = MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
            weights.Add(new(new(name, "pytorch_model.bin", 0, bytes.Length, "F32", shape), bytes));
        }
    }
}
