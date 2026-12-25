using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Speech;

/// <summary>Convolution weights can be folded, split as g/v or represented by PyTorch parametrizations.</summary>
internal static class WaveformKernels
{
    internal static Tensor Kernel(this ModelWeights weights, string path)
    {
        string key = path + ".weight";
        if (weights.Has(key)) return weights[key];
        return weights.Cached(key, () =>
        {
            bool parametrized = weights.Has(path + ".parametrizations.weight.original0");
            var scale = weights[parametrized ? path + ".parametrizations.weight.original0" : key + "_g"];
            var vector = weights[parametrized ? path + ".parametrizations.weight.original1" : key + "_v"];
            return vector * (scale / vector.flatten(1).norm(1, true, 2).unsqueeze(-1));
        });
    }
}
