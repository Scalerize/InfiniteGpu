using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Vision;

/// <summary>Dense and grouped image projections with optional inference batch normalization.</summary>
internal static class ImageConvolution
{
    internal static Tensor Apply(ModelWeights weights, Tensor input, ImageLayer layer, Convolution operation)
    {
        using var scope = NewDisposeScope();
        if (operation.Padding != PaddingMode.Explicit || operation.Axes.Length != 2 ||
            operation.Axes.Any(axis => axis.Before != axis.After))
            throw new NotSupportedException("The image kernel requires symmetric 2D padding.");
        long[] stride = operation.Axes.Select(axis => axis.Stride).ToArray();
        long[] padding = operation.Axes.Select(axis => axis.Before).ToArray();
        long[] dilation = operation.Axes.Select(axis => axis.Dilation).ToArray();
        if (layer.Kernel is { Layout: KernelLayout.OutputInputSpatial or KernelLayout.OutputSpatialInput } filter)
            return weights.Convolve(input, filter.Module, stride, padding,
                dilation, operation.Groups, operation.HasBias, filter.Layout).MoveToOuterDisposeScope();
        var (kernel, bias) = weights.Kernel(layer.Kernel!);
        return nn.functional.conv2d(input, kernel, bias, stride, padding,
            dilation, operation.Groups).MoveToOuterDisposeScope();
    }

    internal static Tensor Apply(ModelWeights weights, Tensor input, string main, string? norm, int stride = 1,
        int dilation = 1, int groups = 1, ImagePadding padding = ImagePadding.Centered, double epsilon = 1e-5)
    {
        using var scope = NewDisposeScope();
        long pad = checked(weights.KernelShape(main, 4)[^1] / 2 * dilation);
        if (padding != ImagePadding.Centered && stride > 1 && pad > 0)
        {
            long Need(long size) => padding == ImagePadding.EndBiased ? 2 * pad - 1 :
                Math.Max(0, 2 * pad - (size - 1) % stride);
            long h = Need(input.size(2)), w = Need(input.size(3));
            if (h != 2 * pad || w != 2 * pad)
            {
                input = nn.functional.pad(input, new long[] { w / 2, w - w / 2, h / 2, h - h / 2 });
                pad = 0;
            }
        }
        var result = weights.Convolve(input, main, [stride, stride], [pad, pad], [dilation, dilation], groups);
        if (norm != null) result = Normalize(weights, result, norm, epsilon);
        return result.MoveToOuterDisposeScope();
    }

    internal static Tensor Normalize(ModelWeights weights, Tensor input, string norm, double epsilon = 1e-5) =>
        nn.functional.batch_norm(input, weights[norm + ".running_mean"], weights[norm + ".running_var"],
            weights[norm + ".weight"], weights[norm + ".bias"], training: false, eps: epsilon);
}
