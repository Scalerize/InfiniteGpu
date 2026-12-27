using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Hub;

/// <summary>A dense tensor may span chunks separated by container metadata, or be
/// stored in quantized blocks. Resolve dense graph addresses against the verified
/// directory of that exact object, never against arbitrary ranges in the container.</summary>
internal sealed class GraphStorage
{
    private readonly record struct Slice(long Start, long End, long Physical, long Limit, GgmlType? Encoding = null);
    private readonly List<Slice> _slices = [];
    internal long AddressBytes { get; private set; }

    private GraphStorage() { }

    internal GraphStorage(IEnumerable<WeightSlice> weights)
    {
        foreach (var weight in weights.OrderBy(w => w.Offset))
        {
            long cursor = weight.Offset, limit = checked(weight.Offset + weight.Length);
            if (AddressBytes > cursor) throw TensorSource.Invalid();
            if (weight.SourceLayout?.Parts is { } parts)
            {
                foreach (var part in parts)
                {
                    long next = checked(cursor + part.Length);
                    _slices.Add(new(cursor, next, part.Start, limit));
                    cursor = next;
                }
                if (cursor != limit) throw TensorSource.Invalid();
            }
            else _slices.Add(new(cursor, limit, cursor, limit));
            AddressBytes = limit;
        }
    }

    /// <summary>GGUF offsets refer to packed objects. Give the graph a separate dense
    /// address space, in the same order, so expansions cannot overlap the next weight.</summary>
    internal static GraphStorage Gguf(GgufHeader header, string key, out WeightSlice[] weights)
    {
        var map = new GraphStorage();
        weights = GgmlRows.Map(header, (item, shape) =>
        {
            string dtype = item.Type switch
            {
                GgmlType.F32 => "F32", GgmlType.F16 => "F16", GgmlType.Bf16 => "BF16", GgmlType.F64 => "F64",
                GgmlType.I8 => "I8", GgmlType.I16 => "I16", GgmlType.I32 => "I32", GgmlType.I64 => "I64",
                _ when GgmlBlock.IsQuantized(item.Type) => "F32",
                _ => throw GgufHeader.Invalid()
            };
            long offset = map.AddressBytes;
            long length = TensorSource.ByteLength(dtype, shape);
            map.AddressBytes = checked(offset + length);
            GgmlType? packed = GgmlBlock.IsQuantized(item.Type) ? item.Type : null;
            var block = GgmlBlock.For(item.Type);
            if (packed == null ? length != item.Length :
                length / sizeof(float) % block.Elements != 0 ||
                length / sizeof(float) / block.Elements * block.Bytes != item.Length)
                throw GgufHeader.Invalid();
            map._slices.Add(new(offset, map.AddressBytes, item.Offset, map.AddressBytes, packed));
            return new WeightSlice(item.Name, key, offset, length, dtype, shape);
        });
        return map;
    }

    internal IEnumerable<GraphPiece> Split(GraphRange range)
    {
        long offset = range.Start;
        var data = range.Target;
        int first = 0, end = _slices.Count;
        while (first < end)
        {
            int middle = (first + end) / 2;
            if (offset >= _slices[middle].End) first = middle + 1;
            else end = middle;
        }
        if (first == _slices.Count || offset < _slices[first].Start ||
            data.Length > _slices[first].Limit - offset) throw TensorSource.Invalid();
        for (int i = first; data.Length > 0; i++)
        {
            var slice = _slices[i];
            int length = (int)Math.Min(slice.End - offset, data.Length);
            long start = offset - slice.Start;
            if (slice.Encoding is { } encoding)
            {
                if (start % sizeof(float) != 0 || length % sizeof(float) != 0) throw TensorSource.Invalid();
                var block = GgmlBlock.For(encoding);
                long element = start / sizeof(float);
                long physical = slice.Physical + element / block.Elements * block.Bytes;
                yield return new(range.Location, physical, data[..length], encoding, (int)(element % block.Elements));
            }
            else yield return new(range.Location, slice.Physical + start, data[..length]);
            offset += length;
            data = data[length..];
        }
    }
}
