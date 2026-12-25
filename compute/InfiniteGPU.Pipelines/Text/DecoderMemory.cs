using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Text;

/// <summary>One key/value store per layer. Cross-attention is projected once, self-attention appends in place.</summary>
internal sealed class DecoderMemory(int layers, int capacity) : IDisposable
{
    private readonly Tensor?[] _selfK = new Tensor[layers];
    private readonly Tensor?[] _selfV = new Tensor[layers];
    private readonly Tensor?[] _crossK = new Tensor[layers];
    private readonly Tensor?[] _crossV = new Tensor[layers];

    internal (Tensor Keys, Tensor Values) Append(int layer, int position, Tensor key, Tensor value)
    {
        if (position < 0 || position + key.size(1) > capacity || key.ndim != 3 || !key.shape.SequenceEqual(value.shape))
            throw new InvalidDataException("Invalid decoder cache position.");
        var keys = _selfK[layer] ??= empty(key.size(0), capacity, key.size(2), dtype: key.dtype).DetachFromDisposeScope();
        var values = _selfV[layer] ??= empty(key.size(0), capacity, key.size(2), dtype: key.dtype).DetachFromDisposeScope();
        keys.narrow(1, position, key.size(1)).copy_(key);
        values.narrow(1, position, value.size(1)).copy_(value);
        return (keys.narrow(1, 0, position + key.size(1)), values.narrow(1, 0, position + value.size(1)));
    }

    internal (Tensor Keys, Tensor Values) Static(int layer, Func<Tensor> projectKeys, Func<Tensor> projectValues)
    {
        _crossK[layer] ??= projectKeys().DetachFromDisposeScope();
        _crossV[layer] ??= projectValues().DetachFromDisposeScope();
        return (_crossK[layer]!, _crossV[layer]!);
    }

    public void Dispose()
    {
        foreach (var list in new[] { _selfK, _selfV, _crossK, _crossV })
            foreach (var item in list) item?.Dispose();
    }
}
