using System.Text.Json;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

public sealed partial class TensorSchema
{
    private TensorProgram DepthwiseImage(string root, bool integrated = false)
    {
        var roles = new DepthwiseKernels(integrated);
        var stem = Shape(root + roles.Stem + ".weight", 4);
        if (stem[1] != 3 || stem[2] != stem[3]) throw new NotSupportedException(TensorProgram.Incomplete);
        int patch = (int)stem[2], width = (int)stem[0];
        ImageNorm(root + roles.StemNorm, width);
        ImageBias(root + roles.Stem, width);
        string stages = root + roles.Stages;
        int groups = Count(stages, ".layers.0." + roles.Depthwise + ".weight");
        var boundaries = new int[groups + 1];
        boundaries[0] = integrated ? -1 : 0; // A separate patch stem emits the first map before stage 1.
        var depths = new int[groups];
        var widths = new int[groups];
        var layers = new List<DepthwiseImageLayer>();
        for (int group = 0; group < groups; ++group)
        {
            string level = $"{stages}{group}.";
            string reduction = level + roles.Reduction;
            if (!(integrated && group == 0) && Has(reduction + "1.weight"))
            {
                var filter = Shape(reduction + "1.weight", 4);
                if (filter[1] != width || filter[2] != filter[3])
                    throw new NotSupportedException(TensorProgram.Incomplete);
                ImageNorm(reduction + "0", width);
                width = (int)filter[0];
                ImageBias(reduction + "1", width);
                layers.Add(new(reduction, width, (int)filter[2], 0, false));
            }
            widths[group] = width;
            depths[group] = Count(level + "layers.", "." + roles.Depthwise + ".weight");
            for (int i = 0; i < depths[group]; i++)
            {
                string layer = $"{level}layers.{i}.";
                int kernel = (int)Shape(layer + roles.Depthwise + ".weight", 4)[2];
                Kernel(layer + roles.Depthwise + ".weight", width, 1, kernel, kernel);
                ImageBias(layer + roles.Depthwise, width);
                ImageNorm(layer + roles.LayerNorm, width);
                int expansion = (int)Shape(layer + roles.Expand + ".weight", 2)[0];
                ImageLinear(layer + roles.Expand, expansion, width);
                ImageLinear(layer + roles.Project, width, expansion);
                if (Has(layer + roles.Scale)) Vector(layer + roles.Scale, width);
                bool response = Has(layer + "grn.weight") || Has(layer + "grn.bias");
                if (response)
                {
                    Kernel(layer + "grn.weight", 1, 1, 1, expansion);
                    Kernel(layer + "grn.bias", 1, 1, 1, expansion);
                }
                layers.Add(new(layer, width, kernel, expansion, response));
            }
            boundaries[group + 1] = layers.Count;
        }
        Dimension("patch_size", patch);
        Dimension("num_channels", 3);
        Dimension("num_stages", groups);
        Dimensions("depths", depths);
        Dimensions("hidden_sizes", widths);
        var image = ImageDimensions("image_size", 224, 224);
        int classes = Has("classifier.weight") ? (int)Shape("classifier.weight", 2)[0] : 0;
        if (classes > 0) ImageLinear("classifier", classes, width);
        if (Has(root + "layernorm.weight")) ImageNorm(root + "layernorm", width);
        string? pooledNorm = null;
        int[]? outputs = null;
        string[]? norms = null;
        if (integrated) Default("layer_norm_eps", 1e-6);
        if (FeatureBackbone)
        {
            if (classes != 0) throw new NotSupportedException(TensorProgram.Incomplete);
            int[] levels = ImageLevels(groups, out string[] names);
            outputs = levels.Select(level => boundaries[level]).ToArray();
            if (outputs[^1] < 0) throw new NotSupportedException("The selected backbone levels contain only the raw input image.");
            layers.RemoveRange(outputs[^1], layers.Count - outputs[^1]);
            if (!integrated)
            {
                norms = levels.Select(level => root + "hidden_states_norms." + names[level]).ToArray();
                for (int i = 0; i < levels.Length; ++i)
                    ImageNorm(norms[i], levels[i] == 0 ? (int)stem[0] : widths[levels[i] - 1]);
            }
        }
        else if (integrated)
        {
            pooledNorm = Has(root + "layer_norm.weight") ? root + "layer_norm" : "layer_norm";
            ImageNorm(pooledNorm, width);
        }
        var geometry = new DepthwiseImageGeometry(root, image.Height, image.Width, patch, (int)stem[0],
            layers.ToArray(), classes, integrated, pooledNorm, outputs, norms);
        geometry.Validate();
        Resolved["depthwise_image"] = JsonSerializer.SerializeToNode(geometry, DepthwiseImageGeometry.Options);
        return classes == 0 ? Model(DepthwiseImageGeometry.Implementation, "image-feature-extraction") :
            Model(DepthwiseImageGeometry.Implementation, "image-classification", "image-feature-extraction");
    }

    private void ImageLinear(string path, int output, int input)
    {
        Matrix(path + ".weight", output, input);
        ImageBias(path, output);
    }

    private void ImageNorm(string path, int width)
    {
        Vector(path + ".weight", width);
        ImageBias(path, width);
    }

    private void ImageBias(string path, int width)
    {
        if (Has(path + ".bias")) Vector(path + ".bias", width);
    }
}
