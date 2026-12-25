using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Planning;
using static TorchSharp.torch;

namespace InfiniteGPU.Language.Transformer;

/// <summary>Optional local input on a decoder leader. Peer packets never carry file names or replacement rows.</summary>
internal interface IDecoderMedia
{
    RotaryGridMap? Coordinates { get; }
    void Apply(DecoderRequest request, Tensor input, CancellationToken ct);
    void Release(Guid session);
}
