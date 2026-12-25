using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Vision;

/// <summary>Residual stages shared by Transformers ResNet, timm backbones and video encoders.</summary>
internal sealed class ResidualBlocks(StageContext stage, string root, string activation, bool timm)
{
    private readonly ModelWeights _weights = stage.Weights;

    private Tensor Conv(Tensor input, string main, string norm, int stride, int dilation = 1, int groups = 1) =>
        ImageConvolution.Apply(_weights, input, main, norm, stride, dilation, groups);

    private Tensor Conv(Tensor x, string root, int stride, int dilation = 1) =>
        Conv(x, root + ".convolution", root + ".normalization", stride, dilation);

    public Tensor Stem(Tensor pixels) => Stem(pixels, root + "conv1", root + "bn1");

    internal Tensor Stem(Tensor pixels, string convolution, string normalization)
    {
        using var scope = NewDisposeScope();
        string stem = root + "embedder.embedder";
        var features = timm ? Conv(pixels, convolution, normalization, 2) : Conv(pixels, stem, 2);
        var values = Neural.Activate(features, activation);
        features.Dispose();
        for (int i = 0; !timm && _weights.Has($"{stem}.layers.{i}.convolution.weight"); ++i)
        {
            stage.Cancellation.ThrowIfCancellationRequested();
            using var branch = Conv(values, $"{stem}.layers.{i}", 1);
            values.Dispose();
            values = Neural.Activate(branch, activation);
        }
        return nn.functional.max_pool2d(values, 3, 2, 1).MoveToOuterDisposeScope();
    }

    internal Tensor Block(Tensor x, VideoResidual layer) =>
        Block(x, layer.Prefix, layer.Bottleneck, layer.Stride, false, 1, layer.Groups);

    internal Tensor Block(Tensor x, ResidualImageUnit layer, bool bottleneck, bool strideFirst) =>
        Block(x, layer.Prefix, layer.Bottleneck ?? bottleneck, layer.Stride, strideFirst, 1, layer.Groups);

    public Tensor Group(Tensor x, int group, int count, bool bottleneck, bool downsample,
        bool downsampleFirst = false, int dilation = 1)
    {
        for (int i = 0; i < count; i++)
        {
            string layer = timm ? $"{root}layer{group + 1}.{i}." : $"{root}encoder.stages.{group}.layers.{i}.";
            int stride = i == 0 && downsample ? 2 : 1;
            x = Block(x, layer, bottleneck, stride, downsampleFirst, i > 0 ? dilation : 1, 1);
        }
        return x;
    }

    private Tensor Block(Tensor x, string layer, bool bottleneck, int stride, bool downsampleFirst,
        int dilation, int groups)
    {
        stage.Cancellation.ThrowIfCancellationRequested();
        using var scope = NewDisposeScope();
        var skip = x;
        if (timm && _weights.Has(layer + "downsample.0.weight"))
            skip = Conv(x, layer + "downsample.0", layer + "downsample.1", stride);
        if (!timm && _weights.Has(layer + "shortcut.convolution.weight"))
            skip = Conv(x, layer + "shortcut", stride);
        if (!timm && _weights.Has(layer + "shortcut.average.convolution.weight"))
        {
            var pooled = stride == 1 ? x :
                nn.functional.avg_pool2d(x, 2L, stride, ceil_mode: true, count_include_pad: false);
            skip = Conv(pooled, layer + "shortcut.average", 1);
        }

        var y = x;
        int last = bottleneck ? 2 : 1;
        for (int k = 0; k <= last; k++)
        {
            int step = k == (bottleneck && !downsampleFirst ? 1 : 0) ? stride : 1;
            int spacing = k == 1 ? dilation : 1;
            string key = layer + $"layer.{k}.";
            y = Conv(y, timm ? layer + $"conv{k + 1}" : key + "convolution",
                timm ? layer + $"bn{k + 1}" : key + "normalization", step, spacing, k == 1 ? groups : 1);
            if (k < last) y = Neural.Activate(y, activation);
        }
        var next = Neural.Activate(y.add_(skip), activation).MoveToOuterDisposeScope();
        x.Dispose();
        return next;
    }
}
