using System.Text.Json;

internal sealed partial class ImageClassificationFixture
{
    private void DepthPyramid(string path, int registers)
    {
        int[] widths = [6, 8, 12];
        int[] scales = [2, 1, 3];
        for (int i = 0; i < widths.Length; i++)
        {
            string key = $"neck.reassemble_stage.layers.{i}.";
            int width = widths[i];
            Filter(key + "projection", width, 10, 1);
            if (i != 1) Filter(key + "resize", width, width, scales[i]);
            Filter($"neck.convs.{i}", 6, width, 3);
            var fusion = $"neck.fusion_stage.layers.{i}.";
            Filter(fusion + "projection", 6, 6, 1);
            for (int r = 1; r <= 2; r++)
            for (int n = 1; n <= 2; n++)
                Filter(fusion + $"residual_layer{r}.convolution{n}", 6, 6, 3);
        }
        Filter("head.conv1", 3, 6, 3);
        Filter("head.conv2", 4, 3, 3);
        Filter("head.conv3", 1, 4, 1);
        Save(path, JsonSerializer.Serialize(new
        {
            backbone_config = new
            {
                image_size = new[] { 8, 10 }, patch_size = 2, num_attention_heads = 2, num_register_tokens = registers,
                out_indices = new[] { 0, 1, -1 }, apply_layernorm = true, hidden_act = "gelu"
            },
            depth_estimation_type = "metric", max_depth = 20, reassemble_factors = new[] { 2, 1, .5 }
        }));
        File.WriteAllText(Path.Combine(path, "preprocessor_config.json"), """{"size":{"height":12,"width":20}}""");

        void Filter(string name, int rows, int columns, int kernel)
        {
            Add(name + ".weight", rows, columns, kernel, kernel);
            Add(name + ".bias", rows);
        }
    }
}
