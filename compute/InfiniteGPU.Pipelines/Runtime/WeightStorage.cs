using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Numerics;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Runtime;

/// <summary>One backing store for weights widened to FP32. Keep the CPU allocator's temporary
/// workspaces separate from long-lived parameters and reuse a single conversion tile.</summary>
internal sealed class WeightStorage : IDisposable
{
    private const int Alignment = 64 / sizeof(float);
    private readonly long _capacity;
    private long _position;
    private Tensor? _storage;
    private Tensor? _tile;

    internal WeightStorage(IEnumerable<WeightSlice> tensors, long streamFromBytes = 0)
    {
        foreach (var tensor in tensors)
        {
            if (streamFromBytes > 0 && ProjectionTiles.ResidentBytes(tensor) >= streamFromBytes) continue;
            long length = tensor.Dimensions.Aggregate(1L, (n, d) => checked(n * d));
            _capacity = checked(_capacity + Align(length));
        }
    }

    private static long Align(long length) => checked(length + Alignment - 1) & -Alignment;

    internal Tensor Reserve(long length)
    {
        long next = checked(_position + Align(length));
        if (next > _capacity) throw new InvalidDataException("Exceeded model weight storage.");
        _storage ??= CpuStorage.Parameter([_capacity], ScalarType.Float32, CPU).DetachFromDisposeScope();
        var view = _storage.narrow(0, _position, length);
        _position = next;
        return view;
    }

    internal Tensor Tile(ScalarType type, int width, long elements)
    {
        long capacity = PipelinePlanner.ConversionBufferBytes / width;
        long count = Math.Min(capacity, elements);
        if (_tile is null || _tile.dtype != type || _tile.size(0) < count)
        {
            _tile?.Dispose();
            _tile = empty(count, type, device: CPU).DetachFromDisposeScope();
        }
        return _tile.narrow(0, 0, count);
    }

    public void Dispose()
    {
        _tile?.Dispose();
        _storage?.Dispose();
    }
}
