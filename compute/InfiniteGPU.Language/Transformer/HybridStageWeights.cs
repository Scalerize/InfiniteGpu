using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Numerics;
using static TorchSharp.torch;

namespace InfiniteGPU.Language.Transformer;

/// <summary>Use the lease's resident or row-streamed projections. Probe fusion only for already packed rows.</summary>
internal sealed class HybridStageWeights(StageWeights weights, TransformerShape shape, AdaptiveMatrix? optimizer,
    IFrozenLinearDevice? device) : IGatedWeights
{
    private readonly FusionPolicy _attention = new(), _feedForward = new();
    public Tensor this[string name] => weights[name];

    public Tensor Project(Tensor input, string name, CancellationToken ct)
    {
        var bias = shape.StateSpace != null || shape.Hybrid?.Geometry.ConvolutionBias == true
            ? weights.Optional(name + ".bias") : null;
        return weights.Projection(name + ".weight").Project(input, bias, ct, optimizer, device);
    }

    public (Tensor, Tensor) Pair(Tensor input, string first, string second, CancellationToken ct)
    {
        if (device == null && weights.ProjectGroup(input, first, second, null, ct) is { } streamed)
            return (streamed[0], streamed[1]);
        var packed = weights.Packed(first[..^"w1".Length]);
        if (packed is null) return (Project(input, first, ct), Project(input, second, ct));
        var trial = _feedForward.ForRows(input.size(0));
        (Tensor, Tensor) pair;
        if (trial.Begin(out long start))
        {
            var values = new FrozenMatrix(packed).Project(input, null, ct, optimizer, device);
            pair = (values.narrow(1, 0, shape.Expansion), values.narrow(1, shape.Expansion, shape.Expansion));
        }
        else pair = (Project(input, first, ct), Project(input, second, ct));
        trial.End(start);
        return pair;
    }

    public (Tensor, Tensor, Tensor) Triple(Tensor input, string first, string second, string third, CancellationToken ct)
    {
        if (device == null && weights.ProjectGroup(input, first, second, third, ct) is { } streamed)
            return (streamed[0], streamed[1], streamed[2]);
        var packed = weights.Packed(first[..^"q_proj".Length]);
        if (packed is null) return (Project(input, first, ct), Project(input, second, ct), Project(input, third, ct));
        var trial = _attention.ForRows(input.size(0));
        (Tensor, Tensor, Tensor) triple;
        if (trial.Begin(out long start))
        {
            var values = new FrozenMatrix(packed).Project(input, null, ct, optimizer, device);
            int q = shape.QueryWidth, kv = shape.KeyValueWidth;
            triple = (values.narrow(1, 0, q), values.narrow(1, q, kv), values.narrow(1, (long)q + kv, kv));
        }
        else triple = (Project(input, first, ct), Project(input, second, ct), Project(input, third, ct));
        trial.End(start);
        return triple;
    }
}
