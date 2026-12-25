using System.Runtime.InteropServices;
using System.Text.Json;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Transformer;
using InfiniteGPU.Pipelines.Vision;
using static TorchSharp.torch;

internal static partial class MediaPromptChecks
{
    internal static async Task GridAsync(string[] args)
    {
        set_num_threads(1);
        var before = Tensor.TotalCount;
        CheckGridMath();
        if (args.Length > 1 || args.Length == 1 && Directory.Exists(args[0]))
            throw new ArgumentException("Expected a fresh destination.");
        var temp = args.Length == 0 ? Directory.CreateTempSubdirectory("InfiniteGPU-Axes-") : Directory.CreateDirectory(args[0]);
        try
        {
            BatchToken[]? first = null;
            var loop = temp.CreateSubdirectory("loop");
            InfiniteGPU.HubTests.LatentFixture.Write(loop.FullName, vision: true);
            HybridTextChecks.WriteTokenizer(loop.FullName);
            File.WriteAllText(Path.Combine(loop.FullName, "processor_config.json"), """
                {
                  "image_processor":{"patch_size":2,"merge_size":2,"temporal_patch_size":2,
                    "min_image_tokens":4,"max_image_tokens":128},
                  "video_processor":{"patch_size":2,"merge_size":2,"temporal_patch_size":2,
                    "min_image_tokens":4,"max_image_tokens":128,"min_frames":4,"max_frames":6}
                }
                """);
            await CheckAsync(loop, "grid", false);
            foreach (bool channelsLast in new[] { false, true })
            {
                var root = temp.CreateSubdirectory(channelsLast ? "last" : "first");
                GridFixture(root.FullName, channelsLast);
                var actual = await CheckAsync(root, "grid", args.Length != 0);
                if (first == null) first = actual;
                else
                {
                    if (actual.Length != first.Length) throw new InvalidDataException("Channel layouts disagree.");
                    double error = first.Zip(actual, Difference).Max();
                    if (!(error <= 1e-5)) throw new InvalidDataException($"Changed output with channel order ({error}).");
                    Console.WriteLine($"PASS channel-first vs channel-last, {actual.Length} tokens, max error {error:E3}");
                }
            }
        }
        finally { if (args.Length == 0) temp.Delete(true); }
        if (Tensor.TotalCount != before) throw new InvalidDataException("A grid retained native tensors.");
    }

    private static void GridFixture(string path, bool channelsLast)
    {
        using var scope = NewDisposeScope();
        using var random = new Generator(2918, CPU);
        var text = new
        {
            model_type = "unrelated_name", hidden_size = 16, intermediate_size = 32, num_hidden_layers = 4,
            num_attention_heads = 2, num_key_value_heads = 1, head_dim = 8, max_position_embeddings = 1024,
            linear_num_key_heads = 1, linear_num_value_heads = 2, linear_key_head_dim = 8, linear_value_head_dim = 8,
            linear_conv_kernel_dim = 4, vocab_size = 32, tie_word_embeddings = true, rms_norm_eps = 1e-6,
            layer_types = new[] { "linear_attention", "full_attention", "linear_attention", "full_attention" },
            rope_parameters = new { mrope_section = new[] { 2, 1, 1 }, mrope_interleaved = true, rope_theta = 10000 }
        };
        var vision = new
        {
            depth = 2, hidden_size = 16, intermediate_size = 32, num_heads = 2, in_channels = 3,
            temporal_patch_size = 2, patch_size = 2, spatial_merge_size = 2, out_hidden_size = 16,
            hidden_act = "gelu_pytorch_tanh", num_position_embeddings = 16,
            deepstack_visual_indexes = Array.Empty<int>(),
            rope_parameters = channelsLast ? null : new { rope_type = "axial", rope_theta = 10000d }
        };
        File.WriteAllBytes(Path.Combine(path, "config.json"), JsonSerializer.SerializeToUtf8Bytes(new
        {
            model_type = "renamed", text_config = text, vision_config = vision,
            image_token_id = 28, video_token_id = 29, vision_start_token_id = 30, vision_end_token_id = 31
        }));
        var processor = new { patch_size = 2, merge_size = 2, temporal_patch_size = 2,
            min_pixels = 64, max_pixels = 2048, min_frames = 4, max_frames = 6,
            do_normalize = true, do_rescale = true, rescale_factor = 1.0 / 255,
            image_mean = new[] { .5, .5, .5 }, image_std = new[] { .5, .5, .5 } };
        File.WriteAllBytes(Path.Combine(path, "processor_config.json"), JsonSerializer.SerializeToUtf8Bytes(
            new { image_processor = processor, video_processor = processor }));
        HybridTextChecks.WriteTokenizer(path);
        var delta = new DeltaGeometry("rara", 1, 2, 8, 4, 8, false, false)
            { Prefix = "language_model.model.", RawParameters = true, ChannelsLast = channelsLast };
        var model = new TransformerShape(4, 16, 32, 2, 1, 8, 32, 1024, true, false,
            10000, 1e-6, QueryKeyNorm: true) { Delta = delta };
        var items = new List<WeightSlice>();
        var payloads = new List<byte[]>();
        foreach (var t in WeightLayout.ForStage(model, new(0, 4), false))
        {
            var values = randn(t.Dimensions, generator: random).mul_(.12);
            bool offset = t.Name.EndsWith("layernorm.weight") || t.Name.EndsWith("q_norm.weight") ||
                t.Name.EndsWith("k_norm.weight") || t.Name == delta.Prefix + "norm.weight";
            if (offset && channelsLast || t.Name.EndsWith("linear_attn.norm.weight")) values.add_(1);
            Add(t.Name, values);
        }

        string root = channelsLast ? "vision_tower." : "model.visual.";
        var kernel = Noise(16, 3, 2, 2, 2);
        Add(root + "patch_embed.proj.weight", channelsLast ? kernel.permute(0, 2, 3, 4, 1).contiguous() : kernel);
        Add(root + "patch_embed.proj.bias", Noise(16));
        Add(root + "pos_embed.weight", Noise(16, 16));
        for (int i = 0; i < vision.depth; i++)
        {
            string layer = root + $"blocks.{i}.";
            Linear(layer + "attn.qkv", 48, 16);
            Linear(layer + "attn.proj", 16, 16);
            Linear(layer + "mlp.linear_fc1", 32, 16);
            Linear(layer + "mlp.linear_fc2", 16, 32);
            Norm(layer + "norm1");
            Norm(layer + "norm2");
        }
        Linear(root + "merger.linear_fc1", 64, 64);
        Linear(root + "merger.linear_fc2", 16, 64);
        Norm(root + "merger.norm");
        using var output = File.Create(Path.Combine(path, "model.safetensors"));
        output.Write(HubClient.CompactHeader(items));
        foreach (var payload in payloads) output.Write(payload);

        Tensor Noise(params long[] shape) => randn(shape, generator: random).mul_(.12);
        void Norm(string name)
        {
            Add(name + ".weight", Noise(16).add_(1));
            Add(name + ".bias", Noise(16));
        }
        void Linear(string name, int rows, int columns)
        {
            Add(name + ".weight", Noise(rows, columns));
            Add(name + ".bias", Noise(rows));
        }
        void Add(string name, Tensor tensor)
        {
            var data = tensor.bytes.ToArray();
            items.Add(new(name, "", 0, data.Length, "F32", tensor.shape));
            payloads.Add(data);
        }
    }

    private static void CheckGridMath()
    {
        using var scope = NewDisposeScope();
        using var random = new Generator(117, CPU);
        double maximum = 0;
        foreach (var (side, height, width, merge, channels) in new[] { (3, 8, 4, 2, 17), (8, 1, 3, 1, 16),
                     (11, 6, 12, 3, 65), (1, 3, 6, 3, 3), (4, 4, 4, 2, 1) })
        {
            var table = randn(new long[] { side * side, channels }, generator: random);
            var result = zeros(height * width, channels);
            GridInterpolation.Add(result, table, side, height, width, merge, default);
            var actual = MemoryMarshal.Cast<byte, float>(result.bytes);
            var values = MemoryMarshal.Cast<byte, float>(table.bytes);
            for (int y = 0; y < height; ++y)
            for (int x = 0; x < width; ++x)
            {
                int row = ((y / merge * (width / merge) + x / merge) * merge + y % merge) * merge + x % merge;
                double u = (double)x * (side - 1) / Math.Max(1, width - 1);
                double v = (double)y * (side - 1) / Math.Max(1, height - 1);
                for (int c = 0; c < channels; ++c)
                {
                    double expected = 0;
                    for (int j = 0; j < side; ++j)
                    for (int i = 0; i < side; ++i)
                        expected += Math.Max(0, 1 - Math.Abs(i - u)) * Math.Max(0, 1 - Math.Abs(j - v)) *
                            values[(j * side + i) * channels + c];
                    maximum = Math.Max(maximum, Math.Abs(expected - actual[row * channels + c]));
                }
            }
        }
        var coords = new RotaryGridMap([new(2, 3, 4)]).Read(0, 20);
        var frequencies = new[] { 1f, .1f, .01f, .001f };
        var rotary = new RotaryTable(frequencies, empty(1), 0, 20, coordinates: coords, axes: new(2, 1, 1, true));
        var cosine = MemoryMarshal.Cast<byte, float>(rotary.Cos.bytes);
        var sine = MemoryMarshal.Cast<byte, float>(rotary.Sin.bytes);
        for (int row = 0; row < 20; row++)
        for (int i = 0; i < 4; i++)
        {
            int position = row < 2 ? row : row >= 14 ? row - 8 : 2 + (i == 1 ? (row - 2) / 4 : i == 2 ? (row - 2) % 4 : 0);
            double angle = position * (double)frequencies[i];
            maximum = Math.Max(maximum, Math.Abs(Math.Cos(angle) - cosine[row * 4 + i]));
            maximum = Math.Max(maximum, Math.Abs(Math.Sin(angle) - sine[row * 4 + i]));
        }
        if (!(maximum < 4e-6)) throw new InvalidDataException($"Grid error {maximum:E4}.");
        Console.WriteLine($"PASS grid interpolation, merge order and multiaxial rotation vs double, max {maximum:E4}");
    }
}
