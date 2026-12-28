using static InfiniteGPU.Compute.Models.Hdf5Fields;

namespace InfiniteGPU.Compute.Models;

/// <summary>Range reader of classic HDF5 (HDF Group file format, sections II, III and IV.A).
/// Accept only named, contiguous, numeric datasets. Object headers can refer to multiple disjoint
/// continuations. All walks are iterative, bounded by the metadata budget and checked for aliases.</summary>
internal sealed partial class Hdf5Directory(string file, long size, int limit, CheckpointRanges ranges)
{
    private readonly Dictionary<long, long> _extents = [];
    private readonly Stack<(long Address, string Path)> _objects = new();
    private readonly HashSet<string> _paths = new(StringComparer.Ordinal);
    private readonly List<WeightSlice> _tensors = [];
    private long _logical;
    private int _offsets, _lengths, _leafMax, _nodeMax;
    private int EntrySize => _offsets + _lengths + 24;

    internal async Task<WeightSlice[]> ReadAsync(ISet<string>? expected = null)
    {
        _objects.Push((await RootAsync(), ""));
        while (_objects.TryPop(out var item))
        {
            var header = await ObjectAsync(item.Address);
            if (header.Group is { } group) await GroupAsync(group.Tree, group.Heap, item.Path);
            else
            {
                if (item.Path.Length == 0) throw Invalid();
                var tensor = header.Weight(item.Path, file);
                Claim(tensor.Offset, tensor.Length);
                _tensors.Add(tensor);
            }
        }
        if (_tensors.Count == 0) throw Invalid();
        long end = 0;
        foreach (var span in _extents.OrderBy(e => e.Key))
        {
            if (span.Key < end) throw Invalid();
            end = span.Value;
        }
        return KerasWeights.Bind(_tensors, size, expected);
    }

    private async Task<long> RootAsync()
    {
        var prefix = await FieldsAsync(0, 24);
        if (prefix.Byte(0) != 0x89 || !prefix.Bytes[1..8].SequenceEqual("HDF\r\n\u001a\n"u8) ||
            prefix.Byte(8) is not (0 or 1) || prefix.UInt32(9) != 0 || prefix.Byte(15) != 0 || prefix.UInt32(20) != 0)
            throw Invalid();
        _offsets = prefix.Byte(13);
        _lengths = prefix.Byte(14);
        _leafMax = 2 * prefix.UInt16(16);
        _nodeMax = 2 * prefix.UInt16(18);
        if (_offsets is not (2 or 4 or 8) || _lengths is not (2 or 4 or 8) || _leafMax == 0 || _nodeMax == 0)
            throw Invalid();
        int skip = prefix.Byte(8) == 1 ? 4 : 0;
        var block = await FieldsAsync(24, skip + 4 * _offsets + EntrySize);
        if (block.Value(skip, _offsets) != 0 || block.Value(skip + 2 * _offsets, _offsets) != size ||
            !block.IsUndefined(skip + 3 * _offsets, _offsets)) throw Invalid();
        return Address(block, skip + 4 * _offsets);
    }

    private async Task<Hdf5Object> ObjectAsync(long address)
    {
        var prefix = await FieldsAsync(address, 16);
        if (prefix.UInt16(0) != 1 || prefix.UInt32(4) != 1 || prefix.UInt32(12) != 0) throw Invalid();
        int messages = prefix.UInt16(2), bytes = Count(prefix.UInt32(8));
        if (messages < 1 || messages > limit / 8) throw Invalid();
        var result = new Hdf5Object(_offsets, _lengths);
        result.Continuations.Enqueue((address + 16, bytes));
        while (result.Continuations.TryDequeue(out var chunk))
        {
            if ((chunk.Count & 7) != 0) throw Invalid();
            result.Parse(await FieldsAsync(chunk.Start, chunk.Count));
            if (result.Messages > messages || result.Continuations.Count > messages - result.Messages) throw Invalid();
        }
        if (result.Messages != messages) throw Invalid();
        return result;
    }

    private async ValueTask<Hdf5Fields> FieldsAsync(long start, int count)
    {
        Claim(start, count);
        return new(await ranges.ReadAsync(start, count));
    }

    private void Claim(long start, long count)
    {
        if (start < 0 || count < 1 || start > size - count || !_extents.TryAdd(start, start + count))
            throw Invalid();
    }
}
