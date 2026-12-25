using System.Text;
using static InfiniteGPU.Compute.Models.Hdf5Fields;

namespace InfiniteGPU.Compute.Models;

internal sealed partial class Hdf5Directory
{
    private static readonly UTF8Encoding Utf8 = new(false, true);

    private async Task GroupAsync(long root, long heap, string path)
    {
        var header = await FieldsAsync(heap, 8 + 2 * _lengths + _offsets);
        if (!header.Bytes[..4].SequenceEqual("HEAP"u8) || header.UInt32(4) != 0) throw Invalid();
        int bytes = Count(header.Value(8, _lengths));
        long address = header.Value(8 + 2 * _lengths, _offsets);
        var names = (await FieldsAsync(address, bytes)).Bytes.ToArray();

        var pending = new Queue<(long Start, int? Level)>();
        pending.Enqueue((root, null));
        while (pending.TryDequeue(out var node))
        {
            int prefix = 8 + 2 * _offsets + _lengths;
            var tree = await FieldsAsync(node.Start, prefix);
            int level = tree.Byte(5), used = tree.UInt16(6);
            if (!tree.Bytes[..4].SequenceEqual("TREE"u8) || tree.Byte(4) != 0 || used > _nodeMax ||
                node.Level.HasValue && node.Level != level) throw Invalid();
            int step = _offsets + _lengths;
            if (used < _nodeMax) Claim(node.Start + prefix + used * step, (_nodeMax - used) * step);
            if (used == 0) continue;
            var entries = await FieldsAsync(node.Start + prefix, used * step);
            var addresses = new long[used];
            for (int i = 0; i < used; i++)
            {
                addresses[i] = entries.Value(i * step, _offsets);
                if (entries.Value(i * step + _offsets, _lengths) >= names.Length) throw Invalid();
            }
            foreach (long child in addresses)
            {
                if (level > 0) pending.Enqueue((child, level - 1));
                else await SymbolsAsync(child, names, path);
            }
        }
    }

    private async Task SymbolsAsync(long start, byte[] names, string path)
    {
        var prefix = await FieldsAsync(start, 8);
        int count = prefix.UInt16(6);
        if (!prefix.Bytes[..4].SequenceEqual("SNOD"u8) || prefix.UInt16(4) != 1 ||
            count == 0 || count > _leafMax) throw Invalid();
        var entries = await FieldsAsync(start + 8, count * EntrySize);
        if (count < _leafMax) Claim(start + 8 + count * EntrySize, (_leafMax - count) * EntrySize);
        for (int i = 0; i < count; i++)
        {
            int entry = i * EntrySize;
            int offset = Count(entries.Value(entry, _lengths));
            if (offset >= names.Length) throw Invalid();
            int length = names.AsSpan(offset).IndexOf((byte)0);
            if (length < 1 || (_logical = checked(_logical + path.Length + length + 1)) > limit) throw Invalid();
            string key = Utf8.GetString(names, offset, length);
            if (key is "." or ".." || key.Contains('/') || key.Contains('\\') || key.Any(char.IsControl)) throw Invalid();
            string name = path.Length == 0 ? key : path + "/" + key;
            if (!_paths.Add(name)) throw Invalid();
            _objects.Push((Address(entries, entry), name));
        }
    }

    private long Address(Hdf5Fields entry, int index)
    {
        int cache = index + _lengths + _offsets;
        if (entry.UInt32(cache) is not (0 or 1) || entry.UInt32(cache + 4) != 0) throw Invalid();
        return entry.Value(index + _lengths, _offsets);
    }
}
