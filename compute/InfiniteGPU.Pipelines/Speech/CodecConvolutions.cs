using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using TorchSharp;
using static TorchSharp.torch;
using F = TorchSharp.torch.nn.functional;

namespace InfiniteGPU.Pipelines.Speech;

internal sealed class CodecConvolutions(ModelWeights weights, CodecEncoderGeometry shape)
{
    internal Tensor Transform(CodecLayer layer, Tensor input)
    {
        using var scope = NewDisposeScope();
        string key = layer.Path;
        var output = layer.Operation switch
        {
            CodecOperation.Input => Convolve(input, key, shape.Snake ? "" : "conv"),
            CodecOperation.Residual => Residual(layer, input),
            CodecOperation.Downsample => Convolve(Activate(input, key), key, shape.Snake ? "conv1" : "conv", layer.Stride),
            CodecOperation.Output => Convolve(Activate(input, key), key, shape.Snake ? "conv2" : "conv"),
            _ => throw new InvalidDataException("Expected a convolutional operation.")
        };
        return output.MoveToOuterDisposeScope();
    }

    private Tensor Activate(Tensor x, string root, int index = 1)
    {
        if (!shape.Snake) return F.elu(x, 1);
        var alpha = weights[root + $"snake{index}.alpha"];
        var periodic = (x * alpha).sin_();
        return periodic.mul_(periodic).div_(alpha + 1e-9).add_(x);
    }

    private Tensor Residual(CodecLayer layer, Tensor input)
    {
        string key = layer.Path;
        var x = Convolve(Activate(input, key), shape.Snake ? key : key + "block.1.",
            shape.Snake ? "conv1" : "conv", dilation: layer.Dilation);
        x = Convolve(Activate(x, key, 2), shape.Snake ? key : key + "block.3.", shape.Snake ? "conv2" : "conv");
        if (!shape.Snake && (weights.Has(key + "shortcut.conv.weight") || weights.Has(key + "shortcut.conv.weight_v") ||
            weights.Has(key + "shortcut.conv.parametrizations.weight.original1")))
            input = Convolve(input, key + "shortcut.", "conv");
        return x.add_(input);
    }

    private Tensor Convolve(Tensor x, string root, string suffix, long stride = 1, long dilation = 1)
    {
        using var scope = NewDisposeScope();
        string path = suffix.Length == 0 ? root[..^1] : root + suffix;
        var kernel = weights.Kernel(path);
        long total = (kernel.size(2) - 1) * dilation + 1 - stride;
        long left = shape.Causal ? total : (total + 1) / 2;
        long right = total - left + (stride - x.size(2) % stride) % stride;
        if ((left | right) != 0)
        {
            long extra = shape.Reflect ? Math.Max(0, Math.Max(left, right) + 1 - x.size(2)) : 0;
            if (extra != 0) x = F.pad(x, new[] { 0L, extra });
            x = F.pad(x, new[] { left, right }, shape.Reflect ? PaddingModes.Reflect : PaddingModes.Constant);
            if (extra != 0) x = x.narrow(2, 0, x.size(2) - extra);
        }
        var result = F.conv1d(x, kernel, weights.Optional(path + ".bias"), stride: stride, dilation: dilation);
        if (shape.GroupNorm)
            result = F.group_norm(result, 1, weights[root + "norm.weight"], weights[root + "norm.bias"]);
        return result.MoveToOuterDisposeScope();
    }
}
