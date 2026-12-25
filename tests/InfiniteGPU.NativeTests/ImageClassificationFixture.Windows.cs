using System.Text.Json;
using InfiniteGPU.Compute.Planning;

internal sealed partial class ImageClassificationFixture
{
    internal void WindowedImage(string path, bool direct, bool continuous, int[]? levels)
    {
        const string prefix = "camera.";
        const int window = 3;
        var names = new WindowProjectionNames(direct);
        Add(prefix + "embeddings.patch_embeddings.projection.weight", 8, 3, 2, 2);
        Add(prefix + "embeddings.position_embeddings", 1, 5 * 7, 8);
        Norm(prefix + "embeddings.norm", 8);
        for (int group = 0; group < 2; ++group)
        {
            string root = $"{prefix}encoder.layers.{group}.";
            int width = 8 << group;
            for (int i = 0; i < 2; ++i)
            {
                string layer = $"{root}blocks.{i}.";
                Norm(layer + "layernorm_before", width);
                Norm(layer + "layernorm_after", width);
                Linear(layer + names.Query, width, width);
                Add(layer + names.Key + ".weight", width, width);
                Linear(layer + names.Value, width, width);
                Linear(layer + names.Output, width, width);
                Linear(layer + names.Expand, width + 7, width);
                Linear(layer + names.Contract, width, width + 7);
                if (continuous)
                {
                    Add(layer + names.Relative + "logit_scale", 2, 1, 1);
                    Linear(layer + names.Relative + "continuous_position_bias_mlp.0", 7, 2);
                    Add(layer + names.Relative + "continuous_position_bias_mlp.2.weight", 2, 7);
                }
                else Add(layer + names.Relative + "relative_position_bias_table", 25, 2);
            }
            if (group == 0)
            {
                Norm(root + "downsample.norm", continuous ? 16 : 32);
                Add(root + "downsample.reduction.weight", 16, 32);
            }
        }
        if (levels == null)
        {
            Norm(prefix + "layernorm", 16);
            Linear("classifier", 3, 16);
        }
        else if (!continuous)
        {
            foreach (int i in levels)
            {
                int level = i < 0 ? 3 + i : i;
                Norm("hidden_states_norms." + (level == 0 ? "stem" : "stage" + level), level == 2 ? 16 : 8);
            }
        }
        Save(path, JsonSerializer.Serialize(new
        {
            architectures = new[] { levels == null ? "ExampleClassifier" : "ExampleBackbone" },
            image_size = new[] { 9, 13 }, window_size = window, out_indices = levels,
            pretrained_window_sizes = new[] { new[] { 7, 5 }, new[] { 0, 0 } }
        }));
    }
}
