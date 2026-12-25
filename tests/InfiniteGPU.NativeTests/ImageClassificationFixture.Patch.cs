using System.Text.Json;

internal sealed partial class ImageClassificationFixture
{
    internal void AbsolutePatches(string folder, bool direct, bool distilled, bool classifier, bool twin = false)
    {
        const string stem = "camera.embeddings.";
        Add(stem + "cls_token", 1, 1, 16);
        if (distilled) Add(stem + "distillation_token", 1, 1, 16);
        Add(stem + "patch_embeddings.projection.weight", 16, 3, 2, 3);
        Add(stem + "position_embeddings", 1, distilled ? 22 : 21, 16);
        Add(stem + "mask_token", 1, 1, 16);
        for (int i = 0; i < 3; ++i)
        {
            string path = direct ? $"camera.layers.{i}." : $"camera.encoder.layer.{i}.";
            Norm(path + "layernorm_before", 16);
            Norm(path + "layernorm_after", 16);
            foreach (string key in new[] { "query", "key", "value" })
            {
                string projection = direct ? $"attention.{key[0]}_proj" : "attention.attention." + key;
                Add(path + projection + ".weight", 16, 16);
            }
            Linear(path + (direct ? "attention.o_proj" : "attention.output.dense"), 16, 16);
            Linear(path + (direct ? "mlp.fc1" : "intermediate.dense"), 23, 16);
            Linear(path + (direct ? "mlp.fc2" : "output.dense"), 16, 23);
        }
        Norm("camera.layernorm", 16);
        if (classifier)
        {
            Linear(twin ? "cls_classifier" : "classifier", 3, 16);
            if (twin) Linear("distillation_classifier", 3, 16);
        }
        else Linear("camera.pooler.dense", 16, 16);
        Save(folder, JsonSerializer.Serialize(new
        {
            image_size = new[] { 9, 16 }, patch_size = new[] { 2, 3 },
            layer_norm_eps = 1e-5, num_attention_heads = 2, qkv_bias = false
        }));
    }
}
