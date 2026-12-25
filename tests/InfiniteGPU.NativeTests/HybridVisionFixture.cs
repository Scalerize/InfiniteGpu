using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using SkiaSharp;
using static TorchSharp.torch;

internal sealed class HybridVisionFixture
{
    private const string Config = """
        {
          "vision_config": {
            "hidden_size": 16, "intermediate_size": 24, "norm_eps": 1e-5,
            "num_attention_heads": 4, "num_key_value_heads": 2, "num_hidden_layers": 3,
            "layer_types": ["conv","full_attention","conv"], "conv_kernel_size": 3,
            "patch_size": 4, "temporal_patch_size": 2, "in_channels": 3, "spatial_merge_size": 2,
            "rope_parameters": { "rope_type": "axial", "rope_theta": 1000000 }
          },
          "text_config": { "hidden_size": 12 },
          "downsample_factor": 2, "projector_hidden_size": 32, "projector_layer_norm_eps": 1e-6,
          "projector_hidden_act": "gelu", "projector_bias": true
        }
        """;

    private const string Processor = """
        {
          "image_processor": {
            "size": { "shortest_edge": 512, "longest_edge": 2048 },
            "patch_size": 4, "temporal_patch_size": 2, "merge_size": 2
          },
          "video_processor": {
            "size": { "shortest_edge": 1024, "longest_edge": 5120 },
            "patch_size": 4, "temporal_patch_size": 2, "merge_size": 2,
            "min_frames": 4, "max_frames": 24, "fps": 2.5
          }
        }
        """;

    private readonly List<(WeightSlice Slice, Tensor Value)> _weights = [];
    internal HybridVisionGeometry Model { get; }
    internal long Bytes => _weights.Sum(t => t.Slice.Length);

    internal HybridVisionFixture(string path, int outputWidth = 12)
    {
        var description = Config.Replace("\"hidden_size\": 12", $"\"hidden_size\": {outputWidth}", StringComparison.Ordinal);
        File.WriteAllText(Path.Combine(path, "config.json"), description);
        File.WriteAllText(Path.Combine(path, "processor_config.json"), Processor);
        using var config = JsonDocument.Parse(description);
        using var processor = JsonDocument.Parse(Processor);
        Model = HybridVisionGeometry.Read(config.RootElement).WithProcessor(processor.RootElement);
        using var random = new Generator(41, CPU);
        void Add(string name, params long[] axes)
        {
            var value = randn(axes, generator: random).mul_(.1f);
            if (axes.Length == 1 && name.EndsWith(".weight", StringComparison.Ordinal)) value.add_(1);
            _weights.Add((new(name, "", 0, value.numel() * sizeof(float), "F32", axes), value));
        }
        const string tower = "model.vision_tower.";
        var stack = Model.Encoder;
        int d = stack.Width;
        Add(tower + "patchifier.weight", d, Model.PatchWidth);
        Add(tower + "embedding_norm.weight", d);
        for (int i = 0; i < stack.Layers; ++i)
        {
            var root = $"{tower}layers.{i}.";
            Add(root + "operator_norm.weight", d);
            Add(root + "ffn_norm.weight", d);
            Add(root + "feed_forward.w1.weight", stack.Expansion, d);
            Add(root + "feed_forward.w3.weight", stack.Expansion, d);
            Add(root + "feed_forward.w2.weight", d, stack.Expansion);
            if (stack.Operators[i] == 'c')
            {
                Add(root + "conv.in_proj.weight", d * 3, d);
                Add(root + "conv.out_proj.weight", d, d);
                Add(root + "conv.spatial_conv.weight", d, 1, stack.Kernel, stack.Kernel);
            }
            else
            {
                int kv = stack.KeyValueHeads * stack.HeadWidth;
                Add(root + "self_attn.q_proj.weight", d, d);
                Add(root + "self_attn.k_proj.weight", kv, d);
                Add(root + "self_attn.v_proj.weight", kv, d);
                Add(root + "self_attn.out_proj.weight", d, d);
                Add(root + "self_attn.q_layernorm.weight", stack.HeadWidth);
                Add(root + "self_attn.k_layernorm.weight", stack.HeadWidth);
            }
        }
        const string output = "model.multi_modal_projector.";
        Add(output + "layer_norm.weight", d);
        Add(output + "layer_norm.bias", d);
        Add(output + "linear_1.weight", Model.ProjectorHiddenSize, Model.MergedWidth);
        Add(output + "linear_1.bias", Model.ProjectorHiddenSize);
        Add(output + "linear_2.weight", Model.TextWidth, Model.ProjectorHiddenSize);
        Add(output + "linear_2.bias", Model.TextWidth);
        using var image = new SKBitmap(48, 32);
        for (int y = 0; y < image.Height; ++y)
        for (int x = 0; x < image.Width; ++x)
            image.SetPixel(x, y, new SKColor((byte)(5 * x), (byte)(7 * y), (byte)(x ^ y)));
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        File.WriteAllBytes(Path.Combine(path, "input.image"), data.ToArray());
        File.WriteAllBytes(Path.Combine(path, "input.video"), VideoFixture.Bytes());
    }

    internal void Materialize(string directory, int block = -1)
    {
        var selected = _weights.Where(t => block == -1 || Model.BlockOf(t.Slice.Name) == block).ToArray();
        using var stream = File.Create(Path.Combine(directory, "model.safetensors"));
        stream.Write(HubClient.CompactHeader(selected.Select(t => t.Slice).ToArray()));
        foreach (var t in selected) stream.Write(t.Value.bytes);
    }
}
