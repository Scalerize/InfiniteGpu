using System.Text.Json;

internal sealed partial class ImageClassificationFixture
{
    internal void DualAttention(string path, bool nested)
    {
        string tower = nested ? "vision_tower." : "model.vision_tower.";
        int[] widths = [6, 8];
        for (int level = 0; level < widths.Length; ++level)
        {
            int channels = widths[level], input = level == 0 ? 3 : widths[level - 1];
            string stem = $"{tower}convs.{level}.";
            string projection = stem + (nested ? "proj" : "conv");
            Add(projection + ".weight", channels, input, 3, 3);
            Add(projection + ".bias", channels);
            Norm(stem + "norm", level == 0 ? channels : input);
            foreach (bool channel in new[] { false, true })
            {
                string layer = $"{tower}blocks.{level}.0." + (channel ? "channel_block." : "spatial_block.");
                for (int j = 1; j <= 2; j++)
                {
                    string conv = layer + $"conv{j}" + (nested ? ".fn.dw" : "");
                    Add(conv + ".weight", channels, 1, 3, 3);
                    Add(conv + ".bias", channels);
                }
                string attention = layer + (channel ? "channel_attn." : "window_attn.");
                Norm(nested ? attention + "norm" : layer + "norm1", channels);
                string project = attention + (nested ? "fn." : "");
                Linear(project + "qkv", 3 * channels, channels);
                Linear(project + "proj", channels, channels);
                Norm(layer + (nested ? "ffn.norm" : "norm2"), channels);
                string ffn = layer + (nested ? "ffn.fn.net." : "ffn.");
                Linear(ffn + "fc1", 3 * channels, channels);
                Linear(ffn + "fc2", channels, 3 * channels);
            }
        }
        string bridge = nested ? "" : "model.multi_modal_projector.";
        string position = bridge + (nested ? "image_pos_embed." : "image_position_embed.");
        Add(position + "column_embeddings.weight", 7, 4);
        Add(position + "row_embeddings.weight", 5, 4);
        if (nested)
        {
            Add(bridge + "visual_temporal_embed.pos_idx_to_embed", 2, 8);
            Add(bridge + "image_projection", 8, 12);
        }
        else Add(bridge + "image_projection.weight", 12, 8);
        Norm(bridge + "image_proj_norm", 12);

        string root = nested ? "language_model.model." : "model.language_model.";
        Add(root + "shared.weight", 32, 12);
        if (nested) Add("language_model.final_logits_bias", 1, 32);
        else Add("lm_head.weight", 32, 12);
        foreach (bool decode in new[] { false, true })
        {
            string stack = root + (decode ? "decoder." : "encoder.");
            Add(stack + "embed_positions.weight", 50, 12);
            Norm(stack + "layernorm_embedding", 12);
            for (int i = 0; i < 2; ++i)
            {
                string block = $"{stack}layers.{i}.";
                Attention(block + "self_attn");
                if (decode) Attention(block + "encoder_attn");
                Linear(block + "fc1", 28, 12);
                Linear(block + "fc2", 12, 28);
                Norm(block + "final_layer_norm", 12);
            }
        }
        Save(path, JsonSerializer.Serialize(new
        {
            vision_config = new
            {
                patch_stride = new[] { 2, 2 }, patch_padding = new[] { 1, 1 },
                patch_prenorm = new[] { false, true }, num_heads = new[] { 2, 4 }, num_groups = new[] { 3, 2 },
                window_size = 3, image_feature_source = new[] { "spatial_avg_pool", "temporal_avg_pool" }
            },
            text_config = new
            {
                encoder_attention_heads = 3, decoder_attention_heads = 2,
                max_position_embeddings = 48, decoder_start_token_id = 2, eos_token_id = 2, forced_bos_token_id = 0
            }
        }));
        var vocabulary = Enumerable.Range(0, 32).ToDictionary(i => i == 0 ? "[UNK]" : $"v{i}", i => i);
        File.WriteAllBytes(Path.Combine(path, "tokenizer.json"), JsonSerializer.SerializeToUtf8Bytes(new
        {
            version = "1.0", pre_tokenizer = new { type = "Whitespace" },
            model = new { type = "WordLevel", unk_token = "[UNK]", vocab = vocabulary }
        }));
        File.WriteAllText(Path.Combine(path, "preprocessor_config.json"),
            """{"size":{"height":10,"width":14},"image_seq_length":13}""");

        void Attention(string prefix)
        {
            foreach (string key in new[] { "q_proj", "k_proj", "v_proj", "out_proj" }) Linear(prefix + "." + key, 12, 12);
            Norm(prefix + "_layer_norm", 12);
        }
    }
}
