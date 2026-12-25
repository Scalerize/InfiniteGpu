using System.Text.Json;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

public sealed partial class TensorSchema
{
    private TensorProgram MobileImage()
    {
        const string stem = "mobile.stem.";
        const string stack = "mobile.units.";
        const string head = "mobile.head.";
        int groups = Count(stack, ".0.bn1.weight");
        var settings = MobileSettings.Read(_config, groups);
        var image = ImageDimensions("image_size", 0, 0);
        var (channels, kernel) = MobileKernel(stem + "conv", 3);
        MobileNorm(stem + "norm", channels);
        int input = channels;
        var units = new List<MobileUnit>();
        for (int group = 0; group < groups; ++group)
        {
            string root = $"{stack}{group}.";
            int layers = Count(root, ".bn1.weight");
            if (settings.Kernels != null && layers != 1) throw new NotSupportedException(TensorProgram.Incomplete);
            for (int i = 0; i < layers; ++i)
            {
                int stride = i == 0 ? settings.Strides[group] : 1;
                var branch = MobileBranch($"{root}{i}.", input, stride, settings.Activations[group]);
                if (settings.Kernels != null && branch.Kernel != settings.Kernels[group])
                    throw new NotSupportedException(TensorProgram.Incomplete);
                if (group == 0 && _config.TryGetProperty("first_layer_is_expansion", out _) &&
                    ImageOption("first_layer_is_expansion", false) != (branch.Projection == MobileProjection.Separable))
                    throw new NotSupportedException(TensorProgram.Incomplete);
                var layer = branch with
                {
                    Padding = settings.Paddings?[group] ?? settings.Padding,
                    Dilation = settings.Dilations?[group] ?? 1,
                    Residual = settings.Skip?[group] ??
                        (branch.Residual && (group != 0 || !_config.TryGetProperty("first_layer_is_expansion", out _)))
                };
                units.Add(layer);
                input = layer.Channels;
            }
        }
        var mask = Has("mobile.mask.classifier.convolution.weight") ? ContextMask(input) : null;
        int features = mask != null && !Has(head + "conv.weight") ? input : MobileKernel(head + "conv", input, 1).Width;
        Dimension("num_features", features);
        Dimension("num_channels", 3);
        if (mask == null && settings.PoolFirst == Has(head + "norm.weight")) throw new NotSupportedException(TensorProgram.Incomplete);
        if (Has(head + "norm.weight")) MobileNorm(head + "norm", features);
        int classes = Has(head + "classifier.weight") ? (int)Shape(head + "classifier.weight", 2)[0] : 0;
        if (classes > 0) ImageLinear(head + "classifier", classes, features);
        var geometry = new MobileImageGeometry(image.Height, image.Width, kernel, channels, settings.Activation,
            settings.Padding, settings.Epsilon, settings.HardGate, units.ToArray(), features, settings.PoolFirst, classes)
            { Mask = mask };
        geometry.Validate();
        _ = geometry.After(geometry.Units.Length);
        if (_tensors.Keys.Any(name => geometry.BlockOf(name) == PipelineNetwork.Unused &&
            !(mask != null && name.StartsWith(head, StringComparison.Ordinal))))
            throw new NotSupportedException(TensorProgram.Incomplete);
        Resolved["mobile_image"] = JsonSerializer.SerializeToNode(geometry, MobileImageGeometry.Options);
        if (mask != null) return Model(MobileImageGeometry.Implementation, "image-segmentation", "image-feature-extraction");
        return classes == 0 ? Model(MobileImageGeometry.Implementation, "image-feature-extraction") :
            Model(MobileImageGeometry.Implementation, "image-classification", "image-feature-extraction");
    }

    private ContextMaskGeometry ContextMask(int input)
    {
        int Projection(string key, int channels)
        {
            string root = "mobile.mask." + key;
            int width = MobileKernel(root + ".convolution", channels, 1).Width;
            MobileNorm(root + ".normalization", width);
            return width;
        }
        int global = Projection("conv_pool", input);
        int local = Projection("conv_aspp", input);
        int hidden = Projection("conv_projection", checked(global + local));
        int labels = MobileKernel("mobile.mask.classifier.convolution", hidden, 1).Width;
        Dimension("num_labels", labels);
        return new(global, local, hidden, labels);
    }

    private MobileUnit MobileBranch(string path, int input, int stride, MobileActivation activation)
    {
        bool direct = Has(path + "conv.weight");
        bool fused = Has(path + "conv_exp.weight");
        bool separable = Has(path + "conv_dw.weight");
        bool project = Has(path + "conv_pwl.weight");
        bool inverted = separable && project;
        if ((direct ? 1 : 0) + (fused ? 1 : 0) + (separable ? 1 : 0) != 1 ||
            Has(path + "conv_pw.weight") != separable || project != (fused || inverted) ||
            Has(path + "bn2.weight") == direct || Has(path + "bn3.weight") != inverted)
            throw new NotSupportedException(TensorProgram.Incomplete);
        var operation = direct ? MobileProjection.Direct : fused ? MobileProjection.Fused :
            inverted ? MobileProjection.Inverted : MobileProjection.Separable;
        int expanded = input;
        if (inverted)
        {
            (expanded, _) = MobileKernel(path + "conv_pw", input, 1);
            MobileNorm(path + "bn1", expanded);
        }
        string spatial = direct ? "conv" : fused ? "conv_exp" : "conv_dw";
        var (width, kernel) = MobileKernel(path + spatial, separable ? 1 : input);
        if (separable && width != expanded) throw new NotSupportedException(TensorProgram.Incomplete);
        MobileNorm(path + (inverted ? "bn2" : "bn1"), width);
        int squeeze = 0;
        if (Has(path + "se.conv_reduce.weight") || Has(path + "se.conv_expand.weight"))
        {
            (squeeze, _) = MobileKernel(path + "se.conv_reduce", width, 1);
            if (MobileKernel(path + "se.conv_expand", squeeze, 1).Width != width)
                throw new NotSupportedException(TensorProgram.Incomplete);
        }
        int output = width;
        if (!direct)
        {
            (output, _) = MobileKernel(path + (project ? "conv_pwl" : "conv_pw"), width, 1);
            MobileNorm(path + (inverted ? "bn3" : "bn2"), output);
        }
        bool skip = stride == 1 && input == output && (!direct || kernel != 1);
        return new(path, operation, activation, stride, kernel, width, squeeze, output, skip);
    }

    private (int Width, int Kernel) MobileKernel(string path, int input, int? kernel = null)
    {
        long[] shape = Shape(path + ".weight", 4);
        int width = (int)shape[0], side = (int)shape[2];
        if (shape[1] != input || shape[3] != side || side % 2 == 0 || kernel != null && kernel != side)
            throw new NotSupportedException(TensorProgram.Incomplete);
        ImageBias(path, width);
        return (width, side);
    }

    private void MobileNorm(string path, int width)
    {
        Vector(path + ".weight", width);
        Vector(path + ".bias", width);
        Vector(path + ".running_mean", width);
        Vector(path + ".running_var", width);
    }
}
