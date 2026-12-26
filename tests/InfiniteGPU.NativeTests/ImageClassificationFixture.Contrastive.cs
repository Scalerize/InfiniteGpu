using System.Text.Json;

internal sealed partial class ImageClassificationFixture
{
    internal void Contrastive(string folder, bool video, bool sigmoid, bool fused, bool tokenizer, int factor = 2)
    {
        const int image = 16, text = 12, patch = 4;
        const int imageLayers = 2, textLayers = 2;
        int projection = sigmoid ? image : 8;
        const string visual = "vision_model.", language = "text_model.";
        Add(visual + "embeddings.patch_embedding.weight", image, 3, patch, patch);
        Add(visual + "embeddings.position_embedding.weight", sigmoid ? 16 : 17, image);
        if (!sigmoid)
        {
            Add(visual + "embeddings.class_embedding", image);
            Norm(visual + "pre_layrnorm", image);
        }
        Stack(visual, imageLayers, image, video);
        Norm(visual + "post_layernorm", image);
        Add(language + "embeddings.token_embedding.weight", 12, text);
        Add(language + "embeddings.position_embedding.weight", 8, text);
        Stack(language, textLayers, text, false);
        Norm(language + "final_layer_norm", text);
        Add("logit_scale", 1);
        if (sigmoid)
        {
            const string pool = visual + "head.";
            Add(pool + "probe", 1, 1, image);
            Add(pool + "attention.in_proj_weight", image * 3, image);
            Add(pool + "attention.in_proj_bias", image * 3);
            Linear(pool + "attention.out_proj", image, image);
            Norm(pool + "layernorm", image);
            Linear(pool + "mlp.fc1", 2 * image, image);
            Linear(pool + "mlp.fc2", image, 2 * image);
            Linear(language + "head", image, text);
            Add("logit_bias", 1);
        }
        else
        {
            Add("visual_projection.weight", projection, image);
            Add("text_projection.weight", projection, text);
        }
        if (video)
        {
            Add("mit.position_embedding", 1, 3, projection);
            Stack("mit.", 2, projection, false);
            Norm("prompts_visual_layernorm", image);
            Add("prompts_visual_projection", image, projection);
            Norm("prompts_generator.layernorm", projection);
            Add("prompts_generator.alpha", projection);
            for (int i = 0; i < 2; ++i)
            {
                string path = $"prompts_generator.decoder.{i}.";
                Attention(path + "cross_attn.", projection, "proj", false);
                Norm(path + "norm1", projection);
                Norm(path + "norm3", projection);
                Linear(path + "mlp.0", 3 * projection, projection);
                Linear(path + "mlp.3", projection, 3 * projection);
            }
        }
        Save(folder, JsonSerializer.Serialize(new
        {
            model_type = video ? "xclip" : sigmoid ? "siglip" : "clip",
            prompt_num_attention_heads = 2, prompt_layers = 2,
            vision_config = new
            {
                image_size = image, patch_size = patch, hidden_size = image, num_attention_heads = 4,
                num_hidden_layers = imageLayers, num_frames = video ? 3 : 1, hidden_act = "gelu",
                mit_num_attention_heads = 2, mit_num_hidden_layers = 2, layer_norm_eps = 1e-5
            },
            text_config = new
            {
                max_position_embeddings = 8, hidden_size = text, num_attention_heads = 3,
                num_hidden_layers = textLayers, hidden_act = "gelu", layer_norm_eps = 1e-5
            }
        }));
        File.WriteAllText(Path.Combine(folder, "preprocessor_config.json"), """{"size":{"height":16,"width":16}}""");
        if (tokenizer) File.WriteAllBytes(Path.Combine(folder, "tokenizer.json"), JsonSerializer.SerializeToUtf8Bytes(new
        {
            version = "1.0", pre_tokenizer = new { type = "Whitespace" },
            model = new
            {
                type = "WordLevel", unk_token = "[UNK]",
                vocab = new[] { "[UNK]", "red", "circle", "green", "square", "a", "small", "dot" }
                    .Select((s, i) => (s, i)).ToDictionary(x => x.s, x => x.i)
            }
        }));

        void Stack(string root, int count, int width, bool messages)
        {
            for (int i = 0; i < count; ++i)
            {
                string path = $"{root}encoder.layers.{i}.";
                if (messages)
                {
                    Linear(path + "message_fc", width, width);
                    Norm(path + "message_ln", width);
                    Attention(path + "message_attn.", width, "out_proj", false);
                }
                Norm(path + "layer_norm1", width);
                Norm(path + "layer_norm2", width);
                Attention(path + "self_attn.", width, "out_proj", fused && root != "mit.");
                int expansion = (root == "mit." || sigmoid && root == visual ? 2 : factor) * width;
                Linear(path + "mlp.fc1", expansion, width);
                Linear(path + "mlp.fc2", width, expansion);
            }
        }

        void Attention(string path, int width, string output, bool packed)
        {
            if (packed) Linear(path + "qkv", 3 * width, width);
            else foreach (string name in new[] { "q_proj", "k_proj", "v_proj" }) Linear(path + name, width, width);
            Linear(path + (packed ? "projection" : output), width, width);
        }
    }
}
