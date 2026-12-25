using System.Buffers;
using System.Buffers.Binary;

namespace InfiniteGPU.Compute.Models;

internal sealed partial class TorchStateDictionary
{
    internal sealed record LegacyContents(Contents Dictionary, Storage[] Storages, long DataStart);

    private sealed class StorageIndex
    {
        internal readonly Dictionary<string, Storage> Entries = new(StringComparer.Ordinal);
        internal int MinimumKeyBytes { get; private set; }
        internal long DataBytes { get; private set; }

        internal void Add(Storage storage)
        {
            if (Entries.TryAdd(storage.Key, storage))
            {
                // A separate pickle repeats every distinct ASCII key, at least SHORT_BINUNICODE
                // plus its length byte. The fresh memo cannot refer back to the tensor dictionary.
                MinimumKeyBytes = checked(MinimumKeyBytes + storage.Key.Length + 2);
                DataBytes = checked(DataBytes + sizeof(long) + storage.Count * storage.Width);
            }
            else if (Entries[storage.Key] != storage) throw Invalid();
        }
    }

    private StorageIndex? _legacy;

    // Legacy torch.save writes magic, version, system details, state and sorted storage keys
    // as five independent records. There is no directory or header length before the first one.
    internal static async Task<LegacyContents> ReadLegacyAsync(byte[] signature, long length, int maxHeaderBytes,
        Func<long, Memory<byte>, CancellationToken, Task> read, CancellationToken ct)
    {
        int limit = (int)Math.Min(length, maxHeaderBytes);
        var buffer = new ArrayBufferWriter<byte>(Math.Min(256, limit));
        buffer.Write(signature);
        await ExtendAsync(Math.Min(160, limit)).ConfigureAwait(false);
        int start = MagicSize(buffer.WrittenSpan);
        var index = new StorageIndex();
        if (await NextAsync(new()).ConfigureAwait(false) is not 1001L ||
            await NextAsync(new()).ConfigureAwait(false) is not Table details ||
            details.GetValueOrDefault("protocol_version") is not 1001L ||
            details.GetValueOrDefault("little_endian") is not true ||
            details.GetValueOrDefault("type_sizes") is not Table sizes ||
            sizes.GetValueOrDefault("short") is not 2L || sizes.GetValueOrDefault("int") is not 4L ||
            sizes.GetValueOrDefault("long") is not (4L or 8L)) throw Invalid();

        var state = new TorchStateDictionary { _legacy = index };
        var root = await NextAsync(state).ConfigureAwait(false);
        var dictionary = Extract(root, state._position, ct);
        long end = length - index.DataBytes;
        if (index.Entries.Count == 0 || end < buffer.WrittenCount || end > limit || end <= start) throw Invalid();
        if (end > buffer.WrittenCount) await ExtendAsync((int)end).ConfigureAwait(false);

        var names = new TorchStateDictionary();
        if (!names.TryRead(buffer.WrittenSpan[start..], ct, out var value) ||
            names._position != end - start || value is not List<object> keys || keys.Count != index.Entries.Count)
            throw Invalid();

        var storages = new Storage[keys.Count];
        for (int i = 0; i < keys.Count; i++)
        {
            if (keys[i] is not string key || !index.Entries.TryGetValue(key, out var storage) ||
                i > 0 && string.CompareOrdinal(storages[i - 1].Key, key) >= 0) throw Invalid();
            storages[i] = storage;
        }
        return new(dictionary, storages, end);

        async Task<object> NextAsync(TorchStateDictionary parser)
        {
            object item;
            while (!parser.TryRead(buffer.WrittenSpan[start..], ct, out item))
            {
                // Never guess a fixed read-ahead into tensor data. Until the first storage,
                // a tensor record and the key list still have to end. After that, the known
                // minimum length of the key list grows as we discover new storages.
                long next = buffer.WrittenCount + Math.Max(8, index.MinimumKeyBytes + 3L);
                next = Math.Max(next, (long)start + Math.Max(parser._frameEnd, parser._operandEnd));
                await ExtendAsync((int)Math.Min(limit, next)).ConfigureAwait(false);
            }
            start += parser._position;
            return item;
        }

        async Task ExtendAsync(int end)
        {
            ct.ThrowIfCancellationRequested();
            int count = end - buffer.WrittenCount;
            if (count < 1) throw Invalid();
            await read(buffer.WrittenCount, buffer.GetMemory(count)[..count], ct).ConfigureAwait(false);
            buffer.Advance(count);
        }
    }

    private static int MagicSize(ReadOnlySpan<byte> prefix)
    {
        if (prefix[0] != 0x80 || prefix[1] is < 2 or > 5) throw Invalid();
        ReadOnlySpan<byte> magic = [0x8a, 10, 0x6c, 0xfc, 0x9c, 0x46, 0xf9, 0x20, 0x6a, 0xa8, 0x50, 0x19, (byte)'.'];
        int start = 2;
        if (prefix[2] == 0x95)
        {
            if (prefix[1] < 4 || BinaryPrimitives.ReadInt64LittleEndian(prefix[3..]) != magic.Length) throw Invalid();
            start += 9;
        }
        if (!prefix[start..].StartsWith(magic)) throw Invalid();
        return start + magic.Length;
    }
}
