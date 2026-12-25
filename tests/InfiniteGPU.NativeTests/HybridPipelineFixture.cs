using System.Text.Json;
using System.Text.Json.Nodes;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using static TorchSharp.torch;

/// <summary>One unrelated repository name, three towers, no model identifier in the selection rules.</summary>
internal static class HybridPipelineFixture
{
    internal static void Write(string directory, bool compressed, bool bfloat16 = false)
    {
        using var scope = NewDisposeScope();
        var configPath = Path.Combine(directory, "config.json");
        var tensors = new List<WeightSlice>();
        var payloads = new List<byte[]>();
        HybridTextChecks.WriteFixture(directory, true, compressed, "model.language_model.", bfloat16);
        var text = JsonNode.Parse(File.ReadAllBytes(configPath))!["text_config"]!.DeepClone();
        text["max_position_embeddings"] = 512;
        Collect();

        var image = new HybridVisionFixture(directory, 16);
        image.Materialize(directory);
        Collect();
        var config = JsonNode.Parse(File.ReadAllBytes(configPath))!;
        config["text_config"] = text;
        config["image_token_id"] = 28;
        config["video_token_id"] = 29;
        config["audio_token_id"] = 30;
        config["audio_encoder_config"] = new JsonObject
        {
            ["num_mel_bins"] = 128, ["conv_channels"] = 2, ["hidden_size"] = 16,
            ["sliding_window"] = 3, ["text_config"] = text.DeepClone()
        };
        File.WriteAllText(configPath, config.ToJsonString());

        using var random = new Generator(79, CPU);
        var audio = HybridGeometry.Read(JsonSerializer.SerializeToElement(text));
        const string prefix = "model.audio_encoder.";
        foreach (var name in new[] { "conv_in", "conv_mid", "conv_end", "lin_mid", "lin_end" })
        {
            bool conv = name.StartsWith("conv", StringComparison.Ordinal);
            int k = conv ? 3 : 1;
            Add(prefix + $"downsample.{name}.weight", 2, conv ? 1 : 2, k, k);
            Add(prefix + $"downsample.{name}.bias", 2);
        }
        Add(prefix + "downsample.lin_out.weight", 16, 32, 1);
        Add(prefix + "downsample.lin_out.bias", 16);
        for (int i = 0; i < audio.Layers; i++)
            foreach (var t in WeightLayout.HybridBlock(audio, prefix + $"lfm.layers.{i}.", i))
                Add(t.Name, t.Dimensions);
        Add(prefix + "lfm.embedding_norm.weight", 16);
        Add("model.audio_projector.layer_norm.weight", 16);
        Add("model.audio_projector.layer_norm.bias", 16);
        foreach (var i in new[] { 1, 2 })
        {
            Add($"model.audio_projector.linear_{i}.weight", 16, 16);
            Add($"model.audio_projector.linear_{i}.bias", 16);
        }
        using var file = File.Create(Path.Combine(directory, "model.safetensors"));
        file.Write(HubClient.CompactHeader(tensors));
        foreach (var payload in payloads) file.Write(payload);

        void Collect()
        {
            var archive = new SafeTensorArchive(directory);
            foreach (var slice in archive.Tensors)
            {
                using var input = File.OpenRead(slice.File);
                input.Position = slice.Offset;
                byte[] data = new byte[checked((int)slice.Length)];
                input.ReadExactly(data);
                tensors.Add(slice);
                payloads.Add(data);
            }
        }

        void Add(string name, params long[] dimensions)
        {
            var values = randn(dimensions, generator: random).mul_(.1f);
            if (name.EndsWith("norm.weight", StringComparison.Ordinal)) values.add_(1f);
            var data = values.bytes.ToArray();
            tensors.Add(new(name, "", 0, data.Length, "F32", dimensions));
            payloads.Add(data);
        }
    }
}
