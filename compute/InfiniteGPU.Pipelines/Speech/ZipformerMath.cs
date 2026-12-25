using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Speech;

internal static class ZipformerMath
{
    internal static Tensor Activation(Tensor x, bool projected, bool right = false)
    {
        using var scope = NewDisposeScope();
        // Swash for the projected stem, Swoosh-R for convolution and Swoosh-L for feed-forward layers.
        var y = projected ? nn.functional.softplus(4 * x - 1).mul_(0.25) :
            nn.functional.softplus(x - (right ? 1 : 4));
        return y.sub_(0.08 * x).sub_(projected ? 0.07831542 : right ? 0.313261687 : 0.035).MoveToOuterDisposeScope();
    }

    internal static void BiasNorm(Tensor x, ModelWeights weights, string prefix)
    {
        using var scope = NewDisposeScope();
        var scale = (x - weights[prefix + "bias"]).square().mean([-1], true).rsqrt_();
        x.mul_(scale.mul_(weights[prefix + "log_scale"].exp()));
    }

    internal static Tensor RmsNorm(Tensor x, ModelWeights weights, string prefix)
    {
        using var scope = NewDisposeScope();
        var eps = weights[prefix + "eps"].square().clamp_min_(1e-12);
        var scale = x.square().mean([-1], true).add_(eps).rsqrt_().mul_(weights[prefix + "scale"]);
        return (x * scale).MoveToOuterDisposeScope();
    }

    internal static Tensor PadFrames(Tensor x, int multiple)
    {
        int pad = (int)((multiple - x.size(0) % multiple) % multiple);
        if (pad == 0) return x;
        using var scope = NewDisposeScope();
        var tail = x.narrow(0, x.size(0) - 1, 1).expand(pad, x.size(1));
        return cat([x, tail], 0).MoveToOuterDisposeScope();
    }

    internal static Tensor Downsample(Tensor x, Tensor bias)
    {
        using var scope = NewDisposeScope();
        int stride = checked((int)bias.size(0));
        var padded = PadFrames(x, stride);
        var windows = padded.reshape(-1, stride, x.size(1));
        return (windows * bias.softmax(0).view(1, stride, 1)).sum(1).MoveToOuterDisposeScope();
    }
}
