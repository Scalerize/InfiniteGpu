using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Speech;

/// <summary>Acoustic residual blocks with either reused probabilities or gated values and running means.</summary>
internal sealed class ZipformerLayer(ModelWeights weights, ZipformerStack stack, bool projected, ZipformerAttention attention)
{
    internal Tensor Transform(Tensor input, int layer)
    {
        using var scope = NewDisposeScope();
        string prefix = stack.LayerPrefix + layer + ".";
        string path = prefix + (projected ? "self_attn." : "self_attn_weights.");
        var x = FeedForward(input, prefix + "feed_forward1").add_(input);
        if (projected)
        {
            x.add_(GatedAttention(input, x, path));
            if (stack.Kernel > 0)
            {
                x.add_(Convolve(x, prefix + "conv_module."));
                x.add_(FeedForward(x, prefix + "feed_forward2"));
            }
            x.sub_(input).mul_(0.25).add_(input);
            SequenceNorm(x, prefix + "norm.");
        }
        else
        {
            var probabilities = attention.Compute(input, path);
            x.add_(Nonlinear(x, prefix + "nonlin_attention.", probabilities));
            for (int i = 1; i <= 2; ++i)
            {
                x.add_(Values(x, prefix + $"self_attn{i}.", probabilities));
                x.add_(Convolve(x, prefix + $"conv_module{i}."));
                x.add_(FeedForward(x, prefix + $"feed_forward{i + 1}"));
                if (i == 1) x.sub_(input).mul_(weights[prefix + "bypass_mid.bypass_scale"]).add_(input);
            }
            ZipformerMath.BiasNorm(x, weights, prefix + "norm.");
            x.sub_(input).mul_(weights[prefix + "bypass.bypass_scale"]).add_(input);
        }
        return x.MoveToOuterDisposeScope();
    }

    private Tensor FeedForward(Tensor x, string prefix)
    {
        using var scope = NewDisposeScope();
        var hidden = weights.Linear(x, prefix + ".in_proj");
        var activated = projected ? nn.functional.silu(hidden) : ZipformerMath.Activation(hidden, false);
        return weights.Linear(activated, prefix + ".out_proj").MoveToOuterDisposeScope();
    }

    private Tensor Nonlinear(Tensor x, string prefix, Tensor probabilities)
    {
        using var scope = NewDisposeScope();
        var parts = weights.Linear(x, prefix + "in_proj").chunk(3, -1);
        var values = parts[0].tanh().mul_(parts[1]);
        var y = probabilities.select(0, 0).matmul(values).mul_(parts[2]);
        return weights.Linear(y, prefix + "out_proj").MoveToOuterDisposeScope();
    }

    private Tensor Values(Tensor x, string prefix, Tensor probabilities)
    {
        using var scope = NewDisposeScope();
        var y = attention.Apply(probabilities, weights.Linear(x, prefix + "in_proj"));
        return weights.Linear(y, prefix + "out_proj").MoveToOuterDisposeScope();
    }

    private Tensor GatedAttention(Tensor input, Tensor x, string prefix)
    {
        using var scope = NewDisposeScope();
        var parts = weights.Linear(x, prefix + "vg_in_proj").chunk(3, -1);
        var values = parts[1].sigmoid().mul_(parts[0]);
        var y = attention.Compute(input, prefix, values).add_(RunningMean(values, prefix)).mul_(parts[2].sigmoid());
        return weights.Linear(y, prefix + "out_proj").MoveToOuterDisposeScope();
    }

    private Tensor RunningMean(Tensor values, string prefix)
    {
        var count = arange(1, values.size(0) + 1, dtype: ScalarType.Float32).unsqueeze(1);
        return values.cumsum(0).div_(count).mul_(weights[prefix + "weighted_mean.weights"]);
    }

    private void SequenceNorm(Tensor x, string prefix)
    {
        using var scope = NewDisposeScope();
        var ballast = weights[prefix + "ballast_frames"].abs().mul_(100);
        var initial = weights[prefix + "ballast_rms"].square().mul_(ballast);
        var count = arange(1, x.size(0) + 1, dtype: ScalarType.Float32).unsqueeze(1).add_(ballast);
        var energy = x.square().mean([-1], true).cumsum(0).add_(initial).clamp_min_(1e-12);
        var scale = count.div_(energy).sqrt_().mul_(weights[prefix + "scale"]).add_(weights[prefix + "offset"]);
        x.mul_(scale).clamp_(-5, 5);
    }

    private Tensor Convolve(Tensor x, string prefix)
    {
        using var scope = NewDisposeScope();
        var parts = weights.Linear(projected ? 3 * x : x, prefix + "in_proj").chunk(2, -1);
        var gate = parts[1].sigmoid();
        Tensor y;
        if (projected)
        {
            var signal = parts[0].transpose(0, 1).unsqueeze(0);
            var filtered = nn.functional.conv1d(signal, weights[prefix + "depthwise_conv.weight"],
                padding: stack.Kernel - 1, groups: stack.Width).narrow(2, 0, x.size(0));
            var h = filtered.squeeze(0).transpose(0, 1).add_(RunningMean(parts[0], prefix)).mul_(gate);
            y = nn.functional.silu(h);
        }
        else
        {
            var signal = gate.mul_(parts[0]).transpose(0, 1).unsqueeze(0);
            var combined = Chunkwise(signal, prefix + "depthwise_conv.");
            y = ZipformerMath.Activation(combined, false, right: true);
        }
        return weights.Linear(y, prefix + "out_proj").MoveToOuterDisposeScope();
    }

    private Tensor Chunkwise(Tensor signal, string prefix)
    {
        long frames = signal.size(2), edge = Math.Min(frames, stack.Kernel);
        var scales = weights[prefix + "chunkwise_conv_scale"];
        var gain = ones(stack.Width, frames);
        gain.narrow(1, 0, edge).add_(scales.select(0, 0).narrow(1, 0, edge));
        gain.narrow(1, frames - edge, edge).add_(scales.select(0, 1).narrow(1, stack.Kernel - edge, edge));
        Tensor Filter(string key) => nn.functional.conv1d(signal, weights[prefix + key + ".weight"],
            weights[prefix + key + ".bias"], padding: stack.Kernel / 2, groups: stack.Width);
        var causal = Filter("causal_conv").narrow(2, 0, frames);
        return Filter("chunkwise_conv").mul_(gain).add_(causal).squeeze(0).transpose(0, 1);
    }
}
