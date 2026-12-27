using InfiniteGPU.Compute.Planning;
using static TorchSharp.torch;

namespace InfiniteGPU.Language.Numerics;

internal static class Pointwise
{
    internal static Tensor Activate(Tensor x, string name) => PointwiseActivation.Parse(name) switch
    {
        PointwiseKind.Gelu => x.gelu(),
        PointwiseKind.TanhGelu => TanhGelu(x),
        PointwiseKind.QuickGelu => x * (x * 1.702).sigmoid(),
        PointwiseKind.Relu => x.relu(),
        PointwiseKind.SquaredRelu => x.relu().square(),
        PointwiseKind.Silu => nn.functional.silu(x),
        PointwiseKind.Tanh => x.tanh(),
        PointwiseKind.Sigmoid => x.sigmoid(),
        PointwiseKind.Mish => x * nn.functional.softplus(x).tanh(),
        PointwiseKind.Identity => x,
        _ => throw new NotSupportedException($"Unsupported activation {name}.")
    };

    private static Tensor TanhGelu(Tensor x)
    {
        // Backward needs the original output of tanh. Half precision kernels can round
        // scalar multiplication differently when the destination aliases an operand.
        if (x.requires_grad || !x.is_cpu() || x.dtype is not (ScalarType.Float32 or ScalarType.Float64))
            return 0.5 * x * (1 + (0.7978845608028654 * (x + 0.044715 * x.pow(3))).tanh());
        using var scope = NewDisposeScope();
        var gate = x.pow(3).mul_(0.044715).add_(x).mul_(0.7978845608028654).tanh_().add_(1);
        return x.mul(0.5).mul_(gate).MoveToOuterDisposeScope();
    }
}
