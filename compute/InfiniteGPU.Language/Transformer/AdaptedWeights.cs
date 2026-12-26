using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using static TorchSharp.torch;

namespace InfiniteGPU.Language.Transformer;

/// <summary>Add low-rank updates after each logical projection, including views of a fused matrix product.</summary>
internal sealed class AdaptedWeights : IGatedWeights
{
    private readonly IGatedWeights _source;
    private readonly DeltaGeometry? _transposeHeads;
    private readonly Dictionary<string, LowRankProjection> _updates = new(StringComparer.Ordinal);

    internal AdaptedWeights(IGatedWeights source, TransformerShape shape, LayerRange layers, AdapterSet adapters)
    {
        _source = source;
        if (!adapters.Enabled) return;
        if (shape.Delta is { RawParameters: false, GroupedProjections: false } delta &&
            delta.KeyHeads != delta.ValueHeads) _transposeHeads = delta;
        for (int layer = layers.Start; layer < layers.End; layer++)
        {
            var targets = AdapterLayout.Layer(shape, layer);
            _updates.Add(targets.First.Name, adapters.Create(targets.First, layer * 2));
            _updates.Add(targets.Second.Name, adapters.Create(targets.Second, layer * 2 + 1));
        }
    }

    public Tensor this[string name] => _source[name];

    public Tensor Project(Tensor input, string name, CancellationToken ct)
    {
        var result = _source.Project(input, name, ct);
        Tensor? fp32 = null;
        return Apply(input, ref fp32, name, result);
    }

    public Tensor PartialSum(Tensor input, string name, CancellationToken ct)
    {
        var result = _source.PartialSum(input, name, ct);
        Tensor? fp32 = null;
        return Apply(input, ref fp32, name, result);
    }

    public (Tensor, Tensor) Pair(Tensor input, string first, string second, CancellationToken ct)
    {
        var (a, b) = _source.Pair(input, first, second, ct);
        Tensor? fp32 = null;
        return (Apply(input, ref fp32, first, a), Apply(input, ref fp32, second, b));
    }

    public (Tensor, Tensor, Tensor) Triple(Tensor input, string first, string second, string third, CancellationToken ct)
    {
        var (a, b, c) = _source.Triple(input, first, second, third, ct);
        Tensor? fp32 = null;
        return (Apply(input, ref fp32, first, a), Apply(input, ref fp32, second, b), Apply(input, ref fp32, third, c));
    }

    private Tensor Apply(Tensor input, ref Tensor? fp32, string name, Tensor value)
    {
        if (!_updates.TryGetValue(name, out var projection)) return value;
        fp32 ??= input.dtype == ScalarType.Float32 ? input : input.to_type(ScalarType.Float32);
        if (_transposeHeads is not { } delta) return value + projection.Forward(fp32, value.dtype);

        // GGUF interleaves repeated value heads by repetition. The adapter keeps the source
        // model's key-major convention so exported LoRA factors remain usable by either file.
        int group = delta.ValueHeads / delta.KeyHeads;
        long tokens = input.size(0);
        if (name.EndsWith(".out_proj", StringComparison.Ordinal))
        {
            var ordered = fp32.view(tokens, group, delta.KeyHeads, delta.Channels)
                .transpose(1, 2).reshape(tokens, delta.ValueWidth);
            return value + projection.Forward(ordered, value.dtype);
        }
        var update = projection.Forward(fp32, value.dtype);
        long queryKey = 2L * delta.KeyWidth;
        var tail = update.narrow(1, queryKey, update.size(1) - queryKey)
            .reshape(tokens, -1, delta.KeyHeads, group, delta.Channels).transpose(2, 3).reshape(tokens, -1);
        return value + cat([update.narrow(1, 0, queryKey), tail], 1);
    }
}
