using System.Text.Json;

internal sealed partial class ImageClassificationFixture
{
    internal void RotatedVideo(string path, int? pool, int heads = 2, int imageSize = 12)
    {
        const string prefix = "camera.encoder.";
        const int width = 40;
        Add(prefix + "embeddings.patch_embeddings.proj.weight", width, 3, 2, 2, 3);
        Add(prefix + "embeddings.patch_embeddings.proj.bias", width);
        for (int i = 0; i < 2; ++i)
        {
            string root = $"{prefix}layer.{i}.";
            foreach (string op in new[] { "query", "key", "value", "proj" })
                Linear(root + "attention." + op, width, width);
            Norm(root + "norm1", width);
            Norm(root + "norm2", width);
            Linear(root + "mlp.fc1", 53, width);
            Linear(root + "mlp.fc2", width, 53);
        }
        Norm(prefix + "layernorm", width);
        // Reconstruction weights must not be sent to a feature-extraction worker.
        Add("camera.predictor.mask_tokens", 4, 1, 16);
        if (pool is int count)
        {
            Add("pooler.query_tokens", 1, 1, width);
            for (int i = 0; i <= count; i++)
            {
                bool query = i == count;
                string pathName = query ? "pooler.cross_attention_layer." : $"pooler.self_attention_layers.{i}.";
                string branch = pathName + (query ? "cross_attn." : "self_attn.");
                foreach (string op in new[] { "q_proj", "k_proj", "v_proj" }) Linear(branch + op, width, width);
                if (!query) Linear(branch + "out_proj", width, width);
                Norm(pathName + "layer_norm1", width);
                Norm(pathName + "layer_norm2", width);
                Linear(pathName + "mlp.fc1", query ? 43 : 51, width);
                Linear(pathName + "mlp.fc2", width, query ? 43 : 51);
            }
            Linear("classifier", 4, width);
        }
        Save(path, JsonSerializer.Serialize(new
        {
            crop_size = imageSize, frames_per_clip = 7, patch_size = new[] { 2, 3 }, tubelet_size = 2,
            num_attention_heads = heads, num_pooler_layers = pool ?? 0, hidden_act = "gelu", layer_norm_eps = 1e-6
        }));
    }
}
