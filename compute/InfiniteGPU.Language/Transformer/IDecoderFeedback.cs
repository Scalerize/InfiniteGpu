using InfiniteGPU.Compute.Execution;
using static TorchSharp.torch;

namespace InfiniteGPU.Language.Transformer;

internal interface ICodebookWeights : IGatedWeights
{
    Tensor Lookup(string name, int[] ids, CancellationToken ct);
}

/// <summary>Local recurrent head. Peers only receive the same decoder activations as for text.</summary>
internal interface IDecoderFeedback
{
    Tensor? Input(DecoderRequest request, CancellationToken ct);
    int Project(DecoderRequest request, Tensor hidden, CancellationToken ct);
    void Release(Guid session);
}
