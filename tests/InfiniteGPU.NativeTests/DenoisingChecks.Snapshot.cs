using System.Text.Json;
using InfiniteGPU.Compute.Models;

internal sealed partial class ImageClassificationFixture
{
    internal void NoiseSnapshot(string path, bool shared)
    {
        Add(shared ? "text_encoder.shared.weight" : "text_encoder.encoder.embed_tokens.weight", 32, 13);
        for (int i = 0; i < 3; i++)
        {
            string layer = $"text_encoder.encoder.block.{i}.layer.";
            string root = layer + "0.SelfAttention.";
            foreach (string op in new[] { "q", "k", "v" }) Add(root + op + ".weight", 12, 13);
            Add(root + "o.weight", 13, 12);
            if (i == 0 || !shared) Add(root + "relative_attention_bias.weight", 8, 3);
            Add(layer + "0.layer_norm.weight", 13);
            Add(layer + "1.layer_norm.weight", 13);
            Add(layer + "1.DenseReluDense.wi_0.weight", 27, 13);
            Add(layer + "1.DenseReluDense.wi_1.weight", 27, 13);
            Add(layer + "1.DenseReluDense.wo.weight", 13, 27);
        }
        Add("text_encoder.encoder.final_layer_norm.weight", 13);
        Add("vae.post_quant_conv.weight", 3, 3, 1, 1, 1);
        Add("vae.decoder.conv_in.weight", 4, 3, 3, 3, 3);
        Add("vae.decoder.conv_out.weight", 3, 4, 3, 3, 3);
        Add("vae.decoder.norm_out.gamma", 4, 1, 1, 1);
        Add("vae.decoder.mid_block.attentions.0.to_qkv.weight", 12, 4, 1, 1);
        Add("vae.decoder.mid_block.attentions.0.proj.weight", 4, 4, 1, 1);
        Add("vae.decoder.mid_block.attentions.0.norm.gamma", 4, 1, 1);
        foreach (string site in new[] { "mid_block.resnets.0", "mid_block.resnets.1", "up_blocks.0.resnets.0" })
        for (int j = 1; j <= 2; j++)
        {
            Add($"vae.decoder.{site}.conv{j}.weight", 4, 4, 3, 3, 3);
            Add($"vae.decoder.{site}.norm{j}.gamma", 4, 1, 1, 1);
        }
        var config = VideoDiffusion(path);
        string Folder(string name) => Directory.CreateDirectory(Path.Combine(path, name)).FullName;
        var archive = new SafeTensorArchive(path);
        foreach (string category in new[] { "transformer", "vae", "text_encoder" })
        {
            string prefix = category + ".";
            var group = archive.Tensors.Where(t => t.Name.StartsWith(prefix, StringComparison.Ordinal))
                .Select(t => t with { Name = t.Name[prefix.Length..] }).ToArray();
            LocalCheckpoint.Write(Folder(category), group);
        }
        File.WriteAllText(Path.Combine(path, "model_index.json"), DenoisingChecks.Components);
        File.WriteAllText(Path.Combine(Folder("scheduler"), "scheduler_config.json"),
            """{"_class_name":"FlowMatchEulerDiscreteScheduler","shift":1.4}""");
        File.WriteAllText(Path.Combine(Folder("vae"), "config.json"),
            """{"z_dim":3,"scale_factor_spatial":1,"scale_factor_temporal":1,"dim_mult":[1],"num_res_blocks":0,"latents_mean":[0,0,0],"latents_std":[1,1,1]}""");
        File.WriteAllBytes(Path.Combine(Folder("transformer"), "config.json"), JsonSerializer.SerializeToUtf8Bytes(config,
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower }));
        File.WriteAllBytes(Path.Combine(Folder("text_encoder"), "config.json"), JsonSerializer.SerializeToUtf8Bytes(new
        {
            num_layers = 3, d_model = 13, num_heads = 3, relative_attention_num_buckets = 8,
            scalable_attention = shared ? (bool?)false : null, feed_forward_proj = "gated-silu"
        }, new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull }));
        var vocabulary = Enumerable.Range(0, 32).ToDictionary(i => i == 0 ? "[UNK]" : $"v{i}", i => i);
        File.WriteAllBytes(Path.Combine(Folder("tokenizer"), "tokenizer.json"), JsonSerializer.SerializeToUtf8Bytes(new
        {
            version = "1.0", pre_tokenizer = new { type = "Whitespace" },
            model = new { type = "WordLevel", unk_token = "[UNK]", vocab = vocabulary }
        }));
    }
}
