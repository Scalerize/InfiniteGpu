using System.Text.Json;
using InfiniteGPU.Compute.Planning;

internal sealed partial class ImageClassificationFixture
{
    internal void LearnedPatches(string path, ImageFeedForward mlp, bool nested, int registers, bool backbone, bool reshape,
        bool depth = false)
    {
        string prefix = depth ? "backbone." : "camera.";
        Add(prefix + "embeddings.cls_token", 1, 1, 10);
        Add(prefix + "embeddings.patch_embeddings.projection.weight", 10, 3, 2, depth ? 2 : 3);
        Add(prefix + "embeddings.patch_embeddings.projection.bias", 10);
        Add(prefix + "embeddings.position_embeddings", 1, 21, 10);
        if (registers > 0) Add(prefix + "embeddings.register_tokens", 1, registers, 10);
        for (int i = 0; i < 2; ++i)
        {
            string layer = $"{prefix}encoder.layer.{i}.";
            foreach (int j in new[] { 1, 2 })
            {
                Norm(layer + "norm" + j, 10);
                Add(layer + $"layer_scale{j}.lambda1", 10);
            }
            if (nested)
            {
                foreach (var role in new[] { "attention.query", "attention.key", "attention.value", "output.dense" })
                    Linear(layer + "attention." + role, 10, 10);
            }
            else foreach (var role in new[] { "q", "k", "v", "o" }) Linear(layer + "attention." + role + "_proj", 10, 10);
            if (mlp == ImageFeedForward.Packed)
            {
                Linear(layer + "mlp.weights_in", 32, 10);
                Linear(layer + "mlp.weights_out", 10, 16);
            }
            else if (mlp == ImageFeedForward.Gated)
            {
                Linear(layer + "mlp.gate_proj", 16, 10);
                Linear(layer + "mlp.up_proj", 16, 10);
                Linear(layer + "mlp.down_proj", 10, 16);
            }
            else
            {
                Linear(layer + "mlp.fc1", 24, 10);
                Linear(layer + "mlp.fc2", 10, 24);
            }
        }
        Norm(prefix + "layernorm", 10);
        if (depth)
        {
            DepthPyramid(path, registers);
            return;
        }
        if (!backbone) Linear("classifier", 3, registers == 0 ? 10 : 20);
        Save(path, JsonSerializer.Serialize(new
        {
            architectures = new[] { backbone ? "ExampleBackbone" : "ExampleForImageClassification" },
            image_size = new[] { 8, 15 }, patch_size = new[] { 2, 3 }, num_attention_heads = 2,
            num_register_tokens = registers, use_swiglu_ffn = mlp != ImageFeedForward.Dense,
            out_indices = new[] { 0, 1, 2 }, apply_layernorm = reshape, reshape_hidden_states = reshape,
            hidden_act = "gelu", id2label = new Dictionary<int, string> { [0] = "one", [1] = "two", [2] = "three" }
        }));
        File.WriteAllText(Path.Combine(path, "preprocessor_config.json"), """{"size":{"height":11,"width":23}}""");
    }
}
