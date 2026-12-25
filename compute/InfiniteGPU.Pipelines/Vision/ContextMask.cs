using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Vision;

internal sealed class ContextMask(StageContext stage, ContextMaskGeometry shape, ModelWeights weights)
{
    internal Tensor Logits(Tensor map)
    {
        using var scope = NewDisposeScope();
        const string root = "mobile.mask.";
        const string merge = root + "conv_projection.";
        const string classifier = root + "classifier.convolution";
        var matrix = weights[merge + "convolution.weight"];

        Tensor Features(Tensor input, string name) =>
            ImageConvolution.Apply(weights, input, root + name + ".convolution", root + name + ".normalization").relu_();

        // The global branch is constant across the grid. Project it once and use
        // it as the bias of the local branch instead of duplicating it per pixel.
        var global = Features(map.mean([2, 3], keepdim: true), "conv_pool");
        var bias = nn.functional.conv2d(global, matrix.narrow(1, 0, shape.Global),
            weights.Optional(merge + "convolution.bias")).flatten();
        var local = matrix.narrow(1, shape.Global, shape.Local).contiguous();
        int length = checked((int)(map.size(2) * map.size(3)));
        int rows = stage.Limits.PrefillChunkTokens;
        if (rows < 1) throw new InvalidDataException("Invalid semantic projection tile.");
        var pixels = map.reshape(1, map.size(1), 1, length);
        var result = empty(1, shape.Labels, 1, length, ScalarType.Float32);
        for (int start = 0; start < length;)
        {
            stage.Cancellation.ThrowIfCancellationRequested();
            using var batch = NewDisposeScope();
            int count = Math.Min(length - start, rows);
            var features = Features(pixels.narrow(3, start, count), "conv_aspp");
            var projection = nn.functional.conv2d(features, local, bias);
            var normalized = ImageConvolution.Normalize(weights, projection, merge + "normalization").relu_();
            result.narrow(3, start, count).copy_(ImageConvolution.Apply(weights, normalized, classifier, null));
            start += count;
        }
        return result.view(1, shape.Labels, map.size(2), map.size(3)).MoveToOuterDisposeScope();
    }
}
