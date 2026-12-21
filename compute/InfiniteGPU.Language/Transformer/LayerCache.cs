using InfiniteGPU.Compute.Planning;
using static TorchSharp.torch;

namespace InfiniteGPU.Language.Transformer;

/// <summary>Pre-allocated, non-growing K/V tensors. Only the valid prefix is exposed to attention.</summary>
internal sealed class LayerCache(TransformerShape model, int context) : IDisposable
{
    private Tensor? _keys;
    private Tensor? _values;

    public (Tensor Key, Tensor Value) Append(Tensor keys, Tensor values, int position, int count)
    {
        // A single prompt filling the entire context has no possible successor. Let attention
        // consume the live projections directly instead of duplicating them in a cache.
        if (position == 0 && count == context) return (keys, values);
        _keys ??= empty(model.KeyValueHeads, context, model.HeadWidth, keys.dtype, keys.device).DetachFromDisposeScope();
        _values ??= empty(model.KeyValueHeads, context, model.HeadWidth, values.dtype, values.device).DetachFromDisposeScope();
        var appendedKeys = _keys.narrow(1, position, count);
        var appendedValues = _values.narrow(1, position, count);
        appendedKeys.copy_(keys);
        appendedValues.copy_(values);
        if (position == 0) return (appendedKeys, appendedValues);
        return (_keys.narrow(1, 0, position + count), _values.narrow(1, 0, position + count));
    }

    public void Dispose()
    {
        _keys?.Dispose();
        _values?.Dispose();
    }
}

internal sealed class SequenceState(TransformerShape model, LayerRange layers, int context) : IDisposable
{
    public int Length { get; set; }
    public LayerCache[] Cache { get; } = Enumerable.Range(0, layers.Count).Select(_ => new LayerCache(model, context)).ToArray();
    public void Dispose()
    {
        foreach (var layer in Cache) layer.Dispose();
    }
}
