using System.Text.Json;

internal sealed partial class ImageClassificationFixture
{
    internal void RotatedPatches(string path, int[]? levels, int registers, bool gated, bool normalize)
    {
        const string prefix = "camera.";
        Add(prefix + "embeddings.cls_token", 1, 1, 16);
        Add(prefix + "embeddings.patch_embeddings.weight", 16, 3, 2, 3);
        if (registers > 0) Add(prefix + "embeddings.register_tokens", 1, registers, 16);
        for (int i = 0; i < 3; ++i)
        {
            string layer = $"{prefix}model.layer.{i}.";
            foreach (int j in new[] { 1, 2 })
            {
                Norm(layer + "norm" + j, 16);
                Add(layer + $"layer_scale{j}.lambda1", 16);
            }
            Add(layer + "attention.k_proj.weight", 16, 16);
            foreach (var role in new[] { "q", "v", "o" }) Linear(layer + "attention." + role + "_proj", 16, 16);
            if (gated) Linear(layer + "mlp.gate_proj", 21, 16);
            Linear(layer + "mlp.up_proj", 21, 16);
            Linear(layer + "mlp.down_proj", 16, 21);
        }
        Norm(prefix + "norm", 16);
        Save(path, JsonSerializer.Serialize(new
        {
            architectures = new[] { levels == null ? "ExampleModel" : "ExampleBackbone" },
            image_size = new[] { 8, 15 }, patch_size = new[] { 2, 3 }, num_attention_heads = 2,
            rope_theta = 75, num_register_tokens = registers, use_gated_mlp = gated, out_indices = levels,
            apply_layernorm = normalize, reshape_hidden_states = !gated, return_class_token = true,
            hidden_act = gated ? "silu" : "gelu"
        }));
        File.WriteAllText(Path.Combine(path, "preprocessor_config.json"),
            """{"size":{"height":11,"width":19},"do_center_crop":null}""");
    }

    internal void IntegratedConvolutions(string path, int[]? levels)
    {
        const string stages = "model.stages.";
        Add(stages + "0.downsample_layers.0.weight", 6, 3, 2, 2);
        Add(stages + "0.downsample_layers.0.bias", 6);
        Norm(stages + "0.downsample_layers.1", 6);
        Norm(stages + "1.downsample_layers.0", 6);
        Add(stages + "1.downsample_layers.1.weight", 9, 6, 2, 2);
        Add(stages + "1.downsample_layers.1.bias", 9);
        for (int group = 0; group < 2; group++)
        for (int block = 0; block < 2; block++)
        {
            int width = group == 0 ? 6 : 9;
            string layer = $"{stages}{group}.layers.{block}.";
            Add(layer + "depthwise_conv.weight", width, 1, 3, 3);
            Add(layer + "depthwise_conv.bias", width);
            Norm(layer + "layer_norm", width);
            Linear(layer + "pointwise_conv1", width * 3, width);
            Linear(layer + "pointwise_conv2", width, width * 3);
            Add(layer + "gamma", width);
        }
        if (levels == null) Norm("layer_norm", 9);
        Save(path, JsonSerializer.Serialize(new
        {
            architectures = new[] { levels == null ? "ExampleModel" : "ExampleBackbone" },
            image_size = new[] { 12, 20 }, layer_norm_eps = 1e-4, out_indices = levels
        }));
    }
}
