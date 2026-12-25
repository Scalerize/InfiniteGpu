using static TorchSharp.torch;

namespace InfiniteGPU.Language.Numerics;

internal static class Pointwise
{
    internal static Tensor Activate(Tensor x, string name) => name switch
    {
        "gelu" or "gelu_python" => x.gelu(),
        "gelu_new" or "gelu_pytorch_tanh" or "gelu_fast" => TanhGelu(x),
        "quick_gelu" => x * (x * 1.702).sigmoid(),
        "relu" => x.relu(),
        "relu2" => x.relu().square(),
        "silu" or "swish" => nn.functional.silu(x),
        "tanh" => x.tanh(),
        "sigmoid" => x.sigmoid(),
        "mish" => x * nn.functional.softplus(x).tanh(),
        "linear" or "identity" => x,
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
