using InfiniteGPU.Language.Transformer;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Runtime;

internal sealed partial class ModelWeights
{
    (Tensor, Tensor) IGatedWeights.Pair(Tensor input, string first, string second, CancellationToken ct) =>
        Pair(input, first, second);

    (Tensor, Tensor, Tensor) IGatedWeights.Triple(Tensor input, string first, string second, string third, CancellationToken ct) =>
        Triple(input, first, second, third);
}
