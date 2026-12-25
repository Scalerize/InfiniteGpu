using System.Text.Json;

/// <summary>Compact layout variants with no dependency on a repository identifier.</summary>
internal sealed partial class ImageClassificationFixture : SyntheticCheckpoint
{
    internal void Relative(string path, bool shared, bool absolute, int localLayers, bool classifier = true)
    {
        const string prefix = "camera.";
        Add(prefix + "embeddings.cls_token", 1, 1, 8);
        Add(prefix + "embeddings.patch_embeddings.projection.weight", 8, 3, 2, 2);
        Add(prefix + "embeddings.patch_embeddings.projection.bias", 8);
        if (absolute) Add(prefix + "embeddings.position_embeddings", 1, 17, 8);
        if (shared) Add(prefix + "encoder.relative_position_bias.relative_position_bias_table", 52, 2);
        for (int i = 0; i < 2; ++i)
        {
            string layer = $"{prefix}encoder.layer.{i}.";
            Norm(layer + "layernorm_before", 8);
            Norm(layer + "layernorm_after", 8);
            Add(layer + "lambda_1", 8);
            Add(layer + "lambda_2", 8);
            var attention = layer + "attention.attention.";
            Linear(attention + "query", 8, 8);
            Add(attention + "key.weight", 8, 8);
            Linear(attention + "value", 8, 8);
            if (i < localLayers) Add(attention + "relative_position_bias.relative_position_bias_table", 52, 2);
            Linear(layer + "attention.output.dense", 8, 8);
            Linear(layer + "intermediate.dense", 16, 8);
            Linear(layer + "output.dense", 8, 16);
        }
        if (classifier)
        {
            Norm(prefix + "pooler.layernorm", 8);
            Linear("classifier", 3, 8);
        }
        Save(path, """{"image_size":8,"num_attention_heads":2,"layer_norm_eps":1e-6}""");
    }

    internal void Depthwise(string path, bool response, bool classifier = true, int[]? levels = null)
    {
        const string prefix = "extractor.";
        Add(prefix + "embeddings.patch_embeddings.weight", 6, 3, 2, 2);
        Add(prefix + "embeddings.patch_embeddings.bias", 6);
        Norm(prefix + "embeddings.layernorm", 6);
        for (int i = 0; i < 2; ++i)
        {
            int width = i == 0 ? 6 : 8;
            string group = $"{prefix}encoder.stages.{i}.";
            if (i > 0)
            {
                Norm(group + "downsampling_layer.0", 6);
                Add(group + "downsampling_layer.1.weight", 8, 6, 2, 2);
                Add(group + "downsampling_layer.1.bias", 8);
            }
            for (int j = 0; j < i + 1; ++j)
            {
                string layer = $"{group}layers.{j}.";
                Add(layer + "dwconv.weight", width, 1, 3, 3);
                Add(layer + "dwconv.bias", width);
                Norm(layer + "layernorm", width);
                Linear(layer + "pwconv1", width * 3, width);
                Linear(layer + "pwconv2", width, width * 3);
                if (response)
                {
                    Add(layer + "grn.weight", 1, 1, 1, width * 3);
                    Add(layer + "grn.bias", 1, 1, 1, width * 3);
                }
                else Add(layer + "layer_scale_parameter", width);
            }
        }
        if (levels != null)
        {
            string[] names = ["patches", "low", "high"];
            foreach (int index in levels)
                Norm(prefix + "hidden_states_norms." + names[index], index == 2 ? 8 : 6);
            Save(path, JsonSerializer.Serialize(new
            {
                architectures = new[] { "ExampleBackbone" }, image_size = new[] { 16, 20 },
                hidden_act = "gelu", stage_names = names, out_features = levels.Select(i => names[i]),
                out_indices = levels
            }));
            return;
        }
        if (classifier)
        {
            Norm(prefix + "layernorm", 8);
            Linear("classifier", 3, 8);
        }
        Save(path, classifier ? """{"image_size":16,"hidden_act":"gelu","layer_norm_eps":1e-6}""" :
            """{"image_size":[16,20],"hidden_act":"gelu","layer_norm_eps":1e-6}""");
    }
}
