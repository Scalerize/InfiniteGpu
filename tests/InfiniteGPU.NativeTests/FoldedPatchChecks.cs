using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Pipelines.Vision;
using SkiaSharp;
using static TorchSharp.torch;

internal static class FoldedPatchChecks
{
    internal static async Task RunAsync(string[] args, CancellationToken ct)
    {
        set_num_threads(1);
        long before = Tensor.TotalCount;
        VerifyPositions(ct);
        foreach (bool tiled in new[] { false, true })
        foreach (bool compressed in new[] { false, true })
        {
            var directory = args is [var root] ? Directory.CreateDirectory(Path.Combine(root,
                $"fold-{(tiled ? "grid" : "rect")}-{(compressed ? "packed" : "dense")}")) :
                Directory.CreateTempSubdirectory("InfiniteGPU-Patches-");
            try
            {
                Write(directory.FullName, tiled, compressed);
                foreach (int count in new[] { 1, 3 })
                    await HybridPipelineChecks.VerifyAsync(directory.FullName, "image-text-to-text",
                        Path.Combine(directory.FullName, "input.image"), count, 0, ct);
            }
            finally { if (args.Length == 0) directory.Delete(true); }
        }
        if (Tensor.TotalCount != before) throw new InvalidDataException("A patch operation retained a tensor.");
    }

    private static void VerifyPositions(CancellationToken ct)
    {
        using var random = new Generator(291, CPU);
        double maximum = 0;
        foreach (var (size, h, w, width) in new[] { (7, 7, 7, 16), (4, 2, 9, 17), (8, 11, 5, 65),
                     (16, 1, 19, 63), (2, 7, 9, 3), (16, 32, 32, 19), (9, 3, 5, 32) })
        {
            using var scope = NewDisposeScope();
            var positions = randn(size * size, width, generator: random);
            var target = randn(h * w, width, generator: random);
            var original = MemoryMarshal.Cast<byte, float>(target.bytes).ToArray();
            GridPositions.Add(target, positions, size, h, w, ct);
            var table = MemoryMarshal.Cast<byte, float>(positions.bytes);
            var actual = MemoryMarshal.Cast<byte, float>(target.bytes);
            double Weight(int source, int index, int total)
            {
                double scale = (double)size / total;
                return Math.Max(0, 1 - Math.Abs(source + .5 - (index + .5) * scale) / Math.Max(1, scale));
            }
            for (int i = 0; i < h * w; i++)
            {
                var values = new double[width];
                double sum = 0;
                for (int p = 0; p < size * size; ++p)
                {
                    double factor = Weight(p / size, i / w, h) * Weight(p % size, i % w, w);
                    sum += factor;
                    for (int j = 0; j < width; ++j) values[j] += factor * table[p * width + j];
                }
                for (int j = 0; j < width; ++j)
                    maximum = Math.Max(maximum, Math.Abs(original[i * width + j] + values[j] / sum - actual[i * width + j]));
            }
        }
        if (!double.IsFinite(maximum) || maximum > 1e-5) throw new InvalidDataException($"Grid error {maximum}.");
        Console.WriteLine($"PASS 7 patch grids, scalar FP64 comparison {maximum:E4}.");
    }

    private static void Write(string directory, bool tiled, bool compressed)
    {
        using var scope = NewDisposeScope();
        using var random = new Generator(972, CPU);
        HybridTextChecks.WriteFixture(directory, true, compressed, "language_model.model.");
        string configPath = Path.Combine(directory, "config.json");
        var description = JsonNode.Parse(File.ReadAllBytes(configPath))!;
        description["model_type"] = "structural_fixture";
        description["text_config"]!["max_position_embeddings"] = 512;
        description["image_token_id"] = 28;
        description["vision_config"] = JsonSerializer.SerializeToNode(new { num_attention_heads = 4 });
        description["projector_use_layernorm"] = compressed;
        description["projector_bias"] = true;
        description["projector_hidden_act"] = "gelu";
        description["use_image_special_tokens"] = tiled;
        description["do_image_splitting"] = tiled;
        File.WriteAllText(configPath, description.ToJsonString());
        var processor = new
        {
            min_image_tokens = 4, max_image_tokens = 16, encoder_patch_size = 4, downsample_factor = 2,
            tile_size = 32, min_tiles = 2, max_tiles = 6, max_pixels_tolerance = 1.2, use_thumbnail = true,
            do_image_splitting = tiled, resample = 2
        };
        if (compressed)
            File.WriteAllBytes(Path.Combine(directory, "processor_config.json"),
                JsonSerializer.SerializeToUtf8Bytes(new { image_processor = processor }));
        else
            File.WriteAllBytes(Path.Combine(directory, "preprocessor_config.json"), JsonSerializer.SerializeToUtf8Bytes(processor));
        File.WriteAllText(Path.Combine(directory, "tokenizer_config.json"),
            """{"image_start_token":"v5","image_end_token":"v6","image_thumbnail":"v7"}""");

        using var image = new SKBitmap(96, 48);
        for (int y = 0; y < image.Height; ++y)
        for (int x = 0; x < image.Width; ++x)
            image.SetPixel(x, y, new SKColor((byte)(2 * x), (byte)(5 * y), (byte)(x ^ y)));
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        File.WriteAllBytes(Path.Combine(directory, "input.image"), data.ToArray());

        var archive = new SafeTensorArchive(directory);
        var items = new List<WeightSlice>();
        var payloads = new List<byte[]>();
        foreach (var t in archive.Tensors)
        {
            using var input = File.OpenRead(t.File);
            input.Position = t.Offset;
            var bytes = new byte[checked((int)t.Length)];
            input.ReadExactly(bytes);
            items.Add(t);
            payloads.Add(bytes);
        }
        const string stem = "vision_tower.";
        Add(stem + "embeddings.patch_embedding.weight", 16, 48);
        Add(stem + "embeddings.patch_embedding.bias", 16);
        Add(stem + "embeddings.position_embedding.weight", 16, 16);
        for (int i = 0; i < 3; ++i)
        {
            string root = stem + $"encoder.layers.{i}.";
            foreach (var projection in new[] { "q_proj", "k_proj", "v_proj", "out_proj" })
                Add(root + "self_attn." + projection + ".weight", 16, 16);
            Add(root + "layer_norm1.weight", 16);
            Add(root + "layer_norm2.weight", 16);
            Add(root + "mlp.fc1.weight", 48, 16);
            Add(root + "mlp.fc2.weight", 16, 48);
        }
        Add(stem + "post_layernorm.weight", 16);
        const string projector = "multi_modal_projector.";
        if (compressed) Add(projector + "layer_norm.weight", 64);
        Add(projector + "linear_1.weight", 32, 64);
        Add(projector + "linear_1.bias", 32);
        Add(projector + "linear_2.weight", 16, 32);
        Add(projector + "linear_2.bias", 16);
        using var output = File.Create(Path.Combine(directory, "model.safetensors"));
        output.Write(HubClient.CompactHeader(items));
        foreach (var bytes in payloads) output.Write(bytes);

        void Add(string name, params long[] dimensions)
        {
            var t = randn(dimensions, generator: random).mul_(.1f);
            if (name.Contains("norm", StringComparison.Ordinal)) t.add_(1f);
            items.Add(new(name, "", 0, t.bytes.Length, "F32", dimensions));
            payloads.Add(t.bytes.ToArray());
        }
    }
}
