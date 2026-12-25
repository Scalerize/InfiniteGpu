namespace InfiniteGPU.Compute.Models;

/// <summary>Bounded random access to binary metadata. Only the exact consumed fields are recorded,
/// even if server inspection uses a larger read window. Views live until the next request.</summary>
internal sealed class CheckpointRanges(long size, int limit, CheckpointRanges.ReadRange read, int readAhead,
    Stream? recording, CancellationToken cancellation, bool randomAccess = false)
{
    internal const int WindowBytes = 64 << 10;
    internal delegate ValueTask ReadRange(long offset, Memory<byte> buffer, CancellationToken ct);
    private readonly Window[] _windows = randomAccess && readAhead > 0
        ? Enumerable.Range(0, Math.Clamp(limit / readAhead, 1, 16)).Select(_ => new Window()).ToArray()
        : [new()];
    private int _next;
    internal int MetadataBytes { get; private set; }

    // A sequential reader may consume the rest of the last window before requesting more.
    // Once the header is parsed this also lets exact field checks reuse its final partial window.
    internal ReadOnlyMemory<byte> Available(long offset, int count)
    {
        if (readAhead <= 0) return default;
        foreach (var item in _windows)
        {
            long index = offset - item.Start;
            if (index >= 0 && index < item.Count)
                return item.Data.AsMemory((int)index, Math.Min(count, item.Count - (int)index));
        }
        return default;
    }

    internal async ValueTask<ReadOnlyMemory<byte>> ReadAsync(long offset, int count)
    {
        cancellation.ThrowIfCancellationRequested();
        if (offset < 0 || count < 1 || count > limit - MetadataBytes || offset > size - count)
            throw TensorSource.Invalid();
        if (readAhead > 0)
        {
            foreach (var item in _windows)
            {
                long index = offset - item.Start;
                if (index >= 0 && index <= item.Count - count)
                    return Record(item.Data.AsMemory((int)index, count));
            }
        }

        // HDF5 tree/heap walks repeatedly cross the same metadata pages. Sequential formats can
        // begin each read at the requested byte and need just one window.
        int skip = randomAccess && readAhead > 0 ? (int)(offset % readAhead) : 0;
        if (count > readAhead - skip) skip = 0;
        long start = offset - skip;
        int length = (int)Math.Min(size - start, Math.Max(count, readAhead));
        // Large metadata fields use a single reusable slot. Other windows only retain read-ahead buffers.
        var window = length > readAhead ? _windows[0] : _windows[_next];
        _next = (_next + 1) % _windows.Length;
        if (window.Data.Length < length) window.Data = GC.AllocateUninitializedArray<byte>(length);
        await read(start, window.Data.AsMemory(0, length), cancellation);
        window.Start = start;
        window.Count = length;
        return Record(window.Data.AsMemory(skip, count));
    }

    private ReadOnlyMemory<byte> Record(ReadOnlyMemory<byte> data)
    {
        recording?.Write(data.Span);
        MetadataBytes += data.Length;
        return data;
    }

    private sealed class Window
    {
        internal byte[] Data = [];
        internal long Start;
        internal int Count;
    }
}
