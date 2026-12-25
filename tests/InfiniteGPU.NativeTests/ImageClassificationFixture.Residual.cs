using System.Text.Json;

internal sealed partial class ImageClassificationFixture
{
    internal void ResidualGroups(string path, bool bottleneck, bool strideFirst, bool early, int[]? levels)
    {
        const string prefix = "camera.";
        void Conv(string name, int input, int output, int side)
        {
            Add(name + ".convolution.weight", output, input, side, side);
            Norm(name + ".normalization", output);
            Add(name + ".normalization.running_mean", output);
            Add(name + ".normalization.running_var", output);
        }

        int input = 5;
        Conv(prefix + "embedder.embedder", 3, input, 5);
        for (int group = 0; group < 2; ++group)
        for (int layer = 0; layer < 2; ++layer)
        {
            string root = $"{prefix}encoder.stages.{group}.layers.{layer}.";
            int output = group == 0 ? 5 : 8;
            int inner = bottleneck ? output / 2 : output;
            if (input != output || group == 0 && layer == 0 && early)
                Conv(root + "shortcut", input, output, 1);
            Conv(root + "layer.0", input, inner, bottleneck ? 1 : 3);
            Conv(root + "layer.1", inner, bottleneck ? inner : output, 3);
            if (bottleneck) Conv(root + "layer.2", inner, output, 1);
            input = output;
        }
        if (levels == null) Linear("classifier.1", 3, input);
        Save(path, JsonSerializer.Serialize(new
        {
            architectures = new[] { levels == null ? "ExampleClassifier" : "ExampleBackbone" },
            image_size = new[] { 29, 33 }, downsample_in_first_stage = early,
            downsample_in_bottleneck = strideFirst, out_indices = levels
        }));
    }
}
