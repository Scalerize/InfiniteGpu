using static TorchSharp.torch;

namespace InfiniteGPU.Language.Transformer;

/// <summary>Compressed history is independent of KV history. Keep the uncompleted group
/// together with its original rotary phases when the next chunk starts mid-group.</summary>
internal sealed class KeyIndexHistory : IDisposable
{
    private Tensor? _pooled;
    private Tensor? _tail;

    internal Tensor? Tail => _tail;

    internal void KeepTail(Tensor? remainder)
    {
        _tail?.Dispose();
        _tail = remainder?.clone().DetachFromDisposeScope();
    }

    internal Tensor Append(Tensor keys, int start, int capacity)
    {
        int added = checked((int)keys.size(0));
        // The last full group can precede more queries in a partial tail.
        // Convert once on append, not once per query over the whole history.
        _pooled ??= empty(capacity, keys.size(1), ScalarType.Float32, keys.device).DetachFromDisposeScope();
        _pooled.narrow(0, start, added).copy_(keys);
        return _pooled.narrow(0, 0, start + added);
    }

    public void Dispose()
    {
        _pooled?.Dispose();
        _tail?.Dispose();
    }
}
