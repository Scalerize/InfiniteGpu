using System.Text.Json;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

public sealed partial class TensorSchema
{
    private TensorProgram ResidualImage(string root)
    {
        string stem = root + "embedder.embedder";
        var first = Shape(stem + ".convolution.weight", 4);
        int width = (int)first[0], kernel = (int)first[2];
        ResidualProjection(stem, 3, width, kernel);
        Dimension("num_channels", 3);
        var stems = new List<ResidualStemLayer> { new(kernel, width) };
        if (Has(stem + ".layers.0.convolution.weight"))
        {
            int count = Count(stem + ".layers.", ".convolution.weight");
            for (int i = 0; i < count; ++i)
            {
                string path = stem + $".layers.{i}";
                var shape = Shape(path + ".convolution.weight", 4);
                ResidualProjection(path, width, (int)shape[0], (int)shape[2]);
                width = (int)shape[0];
                stems.Add(new((int)shape[2], width));
            }
        }
        Dimension("embedding_size", width);
        int stemChannels = width;

        string stack = root + "encoder.stages.";
        const string firstKernel = ".layer.0.convolution.weight";
        bool bottleneck = Has(stack + "0.layers.0.layer.2.convolution.weight");
        bool firstStride = ImageOption("downsample_in_first_stage", false);
        bool strideFirst = ImageOption("downsample_in_bottleneck", false);
        int groups = Count(stack, ".layers.0" + firstKernel);
        var depths = new int[groups];
        var widths = new int[groups];
        var boundaries = new int[groups + 1];
        var units = new List<ResidualImageUnit>();
        for (int group = 0; group < groups; ++group)
        {
            string level = $"{stack}{group}.layers.";
            depths[group] = Count(level, firstKernel);
            for (int i = 0; i < depths[group]; ++i)
            {
                string layer = $"{level}{i}.";
                int stride = i == 0 && (group != 0 || firstStride) ? 2 : 1;
                string branch = layer + "layer.";
                int inner = (int)Shape(branch + "0.convolution.weight", 4)[0];
                bool narrow = Has(branch + "2.convolution.weight");
                int output = (int)Shape(branch + (narrow ? "2" : "1") + ".convolution.weight", 4)[0];
                int columns = (int)Shape(branch + "1.convolution.weight", 4)[1];
                if (inner % columns != 0 || (narrow ? inner : output) % (inner / columns) != 0 ||
                    i > 0 && output != width)
                    throw new NotSupportedException(TensorProgram.Incomplete);
                ResidualProjection(branch + "0", width, inner, narrow ? 1 : 3);
                ResidualProjection(branch + "1", columns, narrow ? inner : output, 3);
                if (narrow) ResidualProjection(branch + "2", inner, output, 1);
                string skip = layer + (Has(layer + "shortcut.average.convolution.weight") ? "shortcut.average" : "shortcut");
                if (stride != 1 || width != output || Has(skip + ".convolution.weight"))
                    ResidualProjection(skip, width, output, 1);
                units.Add(new(layer, stride, inner, output) { Bottleneck = narrow, Groups = inner / columns });
                width = output;
            }
            widths[group] = width;
            boundaries[group + 1] = units.Count;
        }
        string kind = units.Any(u => u.Bottleneck != bottleneck) ? "mixed" : bottleneck ? "bottleneck" : "basic";
        if (_config.TryGetProperty("layer_type", out var type) &&
            (type.ValueKind != JsonValueKind.String || type.GetString() != kind))
            throw new NotSupportedException(TensorProgram.Incomplete);
        Resolved["layer_type"] = kind;
        Dimensions("depths", depths);
        Dimensions("hidden_sizes", widths);
        int classes = Has("classifier.1.weight") ? (int)Shape("classifier.1.weight", 2)[0] : 0;
        if (classes > 0) ImageLinear("classifier.1", classes, width);
        int[]? outputs = null;
        if (FeatureBackbone)
        {
            if (classes != 0) throw new NotSupportedException(TensorProgram.Incomplete);
            outputs = ImageLevels(groups).Select(i => boundaries[i]).ToArray();
            units.RemoveRange(outputs[^1], units.Count - outputs[^1]);
        }
        var image = ImageDimensions("image_size", 224, 224);
        var geometry = new ResidualImageGeometry(root, image.Height, image.Width, kernel, stemChannels, bottleneck,
            strideFirst, units.ToArray(), classes, outputs) { StemLayers = stems.Count > 1 ? stems.ToArray() : null };
        geometry.Validate();
        Resolved["residual_image"] = JsonSerializer.SerializeToNode(geometry, ResidualImageGeometry.Options);
        return classes == 0 ? Model("resnet", "image-feature-extraction") :
            Model("resnet", "image-classification", "image-feature-extraction");
    }

    private void ResidualProjection(string name, int input, int output, int side)
    {
        Kernel(name + ".convolution.weight", output, input, side, side);
        ImageBias(name + ".convolution", output);
        string norm = name + ".normalization";
        Vector(norm + ".weight", output);
        Vector(norm + ".bias", output);
        Vector(norm + ".running_mean", output);
        Vector(norm + ".running_var", output);
    }
}
