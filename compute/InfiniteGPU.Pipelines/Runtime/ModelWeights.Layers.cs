using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Transformer;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Runtime;

internal sealed partial class ModelWeights
{
    internal Tensor Normalize(Tensor input, string name, bool rms, double epsilon) => rms
        ? DecoderBlock.Normalize(input, this[name + ".weight"], epsilon) : Norm(input, name, epsilon);

    internal Tensor Gated(Tensor input, string root, string activation, double limit = 0)
    {
        using var scope = NewDisposeScope();
        var (gate, up) = Pair(input, root + "gate_proj", root + "up_proj");
        if (limit > 0)
        {
            gate.clamp_(double.NegativeInfinity, limit);
            up.clamp_(-limit, limit);
        }
        return Linear(Neural.Activate(gate, activation).mul_(up), root + "down_proj").MoveToOuterDisposeScope();
    }

    internal (Tensor Weight, Tensor? Bias) Kernel(ConvolutionKernel kernel)
    {
        var w = this[kernel.Module + ".weight"];
        if (kernel.Layout != KernelLayout.OutputInputSpatial)
            w = w.permute(kernel.Permutation(checked((int)w.ndim)));
        return (w, kernel.Bias ? this[kernel.Module + ".bias"] : null);
    }
}
