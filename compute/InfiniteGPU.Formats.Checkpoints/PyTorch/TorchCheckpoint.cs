using System.Buffers.Binary;
using System.Text;

namespace InfiniteGPU.Compute.Models;

/// <summary>
/// Index torch.save storage records locally or with exact HTTP ranges. Only metadata is read
/// for planning, including on legacy checkpoints that have no ZIP directory.
/// </summary>
internal static partial class TorchCheckpoint
{
    internal sealed record Index(WeightSlice[] Weights, System.Text.Json.JsonElement? Description, long MetadataBytes)
    {
        internal bool Zip64 { get; init; }
        internal bool HasTensorRanges => Zip64 && Weights.All(w => w.SourceLayout == null);
    }
    private readonly record struct Entry(string Name, long Offset, long Length, int NameBytes, bool HasDescriptor)
    {
        // torch.serialization._get_offset (PyTorch 2.10, 449b17684101): miniz writes
        // wide sizes for a late local header even if this particular storage is tiny.
        // The archive-wide ZIP64 trailer alone says nothing about an individual record.
        internal int DescriptorBytes => !HasDescriptor || Length == 0 ? 0 :
            Offset >= uint.MaxValue || Length >= uint.MaxValue ? 24 : 16;
    }
    private readonly record struct Record(long Offset, long Length)
    {
        internal long PreviousPayloadEnd { get; init; } = -1;
    }
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static WeightSlice[] Read(string path, int maxHeaderBytes)
    {
        using var stream = File.OpenRead(path);
        return ReadAsync(path, stream.Length, maxHeaderBytes, (offset, memory, _) =>
        {
            stream.Position = offset;
            stream.ReadExactly(memory.Span);
            return Task.CompletedTask;
        }, CancellationToken.None).GetAwaiter().GetResult();
    }

    internal static async Task<WeightSlice[]> ReadAsync(string file, long length, int maxHeaderBytes,
        Func<long, Memory<byte>, CancellationToken, Task> read, CancellationToken ct) =>
        (await DescribeAsync(file, length, maxHeaderBytes, read, ct).ConfigureAwait(false)).Weights;

    internal static async Task<Index> DescribeAsync(string file, long length, int maxHeaderBytes,
        Func<long, Memory<byte>, CancellationToken, Task> read, CancellationToken ct, Access access = default)
    {
        try
        {
            if (length < 98 || maxHeaderBytes < 98) throw Invalid();
            ct.ThrowIfCancellationRequested();
            async Task ReadMetadataAsync(long offset, Memory<byte> data, CancellationToken token)
            {
                await read(offset, data, token).ConfigureAwait(false);
                access.Recording?.Write(data.Span);
            }
            var signature = new byte[4];
            await ReadMetadataAsync(0, signature, ct).ConfigureAwait(false);
            if (signature[0] == 0x80)
                return await LegacyAsync(file, signature, length, maxHeaderBytes, read, access, ct).ConfigureAwait(false);
            if (U32(signature, 0) != 0x04034b50) throw Invalid();

            // The supported ZIP64 trailer has a fixed layout. A larger speculative read can
            // already contain the last layer's tensor bytes before placement is known.
            var tail = new byte[98];
            await ReadMetadataAsync(length - tail.Length, tail, ct).ConfigureAwait(false);
            var (offset, size) = Directory(tail, length, out bool zip64);
            if (size <= 0 || size > maxHeaderBytes) throw Invalid();

            async Task<ReadOnlyMemory<byte>> Bytes(long start, long count)
            {
                if (start < 0 || count < 0 || count > maxHeaderBytes || start > length - count) throw Invalid();
                if (start >= length - tail.Length)
                    return tail.AsMemory((int)(start - (length - tail.Length)), (int)count);
                var result = GC.AllocateUninitializedArray<byte>((int)count);
                await ReadMetadataAsync(start, result, ct).ConfigureAwait(false);
                return result;
            }

            var directory = await Bytes(offset, size).ConfigureAwait(false);
            var records = ReadDirectory(directory.Span, offset, ct);
            if (!records.TryGetValue("data.pkl", out var meta) || meta.Length > maxHeaderBytes - size)
                throw Invalid();
            if (records.TryGetValue("byteorder", out var order))
            {
                if (order.Length != 6 ||
                    !(await Bytes(order.Offset, order.Length).ConfigureAwait(false)).Span.SequenceEqual("little"u8))
                    throw new NotSupportedException("Expected little-endian tensor storage.");
            }
            var descriptors = await Bytes(meta.Offset, meta.Length).ConfigureAwait(false);
            return Build(file, TorchStateDictionary.Read(descriptors.Span, ct), records, size + meta.Length)
                with { Zip64 = zip64 };
        }
        catch (Exception ex) when (ex is OverflowException or ArgumentException or IndexOutOfRangeException)
        {
            throw new InvalidDataException("Malformed torch.save archive.", ex);
        }
    }

    private static Index Build(string file, TorchStateDictionary.Contents data, Dictionary<string, Record> records,
        long metadataBytes)
    {
        var (items, description) = data;
        var slices = new WeightSlice[items.Count];
        int i = 0;
        foreach (var (name, tensor) in items)
        {
            var storage = tensor.Storage;
            if (!records.TryGetValue("data/" + storage.Key, out var record) ||
                record.Length != checked(storage.Count * storage.Width)) throw Invalid();
            long previous = tensor.First == 0 ? record.PreviousPayloadEnd : -1;
            slices[i] = new(name, file, checked(record.Offset + tensor.First * storage.Width),
                checked(tensor.Count * storage.Width), storage.DType, tensor.Dimensions)
            {
                PreviousPayloadEnd = previous,
                SourceLayout = tensor.Kernel ? new(true, null, previous) : null
            };
            slices[i++].ValidateExtent(checked(record.Offset + record.Length));
        }
        return new(slices, description, metadataBytes);
    }

    private static Record Directory(ReadOnlySpan<byte> tail, long bytes, out bool zip64)
    {
        // torch.save writes a single ZIP64 archive without comments or variable-length trailers.
        var end = tail[^22..];
        if (U32(end, 0) != 0x06054b50 || U32(end, 4) != 0 || U16(end, 20) != 0) throw Invalid();
        long offset = U32(end, 16), size = U32(end, 12), limit = bytes - 22;
        zip64 = U32(tail, tail.Length - 42) == 0x07064b50;
        if (zip64)
        {
            var wide = tail[^98..];
            if (U32(wide, 0) != 0x06064b50 || I64(wide, 4) != 44 || I64(wide, 16) != 0 ||
                I64(wide, 64) != bytes - 98 || U32(wide, 72) != 1) throw Invalid();
            size = I64(wide, 40);
            offset = I64(wide, 48);
            limit = bytes - 98;
        }
        if (offset <= 0 || size <= 0 || offset != limit - size) throw Invalid();
        return new(offset, size);
    }

    private static Dictionary<string, Record> ReadDirectory(ReadOnlySpan<byte> directory, long end, CancellationToken ct)
    {
        var entries = new List<Entry>();
        string? prefix = null;
        while (!directory.IsEmpty)
        {
            if ((entries.Count & 255) == 0) ct.ThrowIfCancellationRequested();
            if (directory.Length < 46 || U32(directory, 0) != 0x02014b50 || (U16(directory, 8) & ~0x808) != 0 ||
                U16(directory, 10) != 0 || U16(directory, 34) != 0) throw Invalid();
            bool descriptor = (U16(directory, 8) & 8) != 0;
            int nameBytes = U16(directory, 28), extraBytes = U16(directory, 30);
            string name = Utf8.GetString(directory.Slice(46, nameBytes));
            int slash = name.IndexOf('/');
            if (slash < 1 || name.Contains('\\') || name.Contains('\0')) throw Invalid();
            prefix ??= name[..(slash + 1)];
            if (!name.StartsWith(prefix, StringComparison.Ordinal)) throw Invalid();

            long stored = U32(directory, 20), length = U32(directory, 24), offset = U32(directory, 42);
            var extra = directory.Slice(46 + nameBytes, extraBytes);
            if (stored == uint.MaxValue || length == uint.MaxValue || offset == uint.MaxValue)
            {
                var data = Zip64(extra);
                if (length == uint.MaxValue) { length = I64(data, 0); data = data[8..]; }
                if (stored == uint.MaxValue) { stored = I64(data, 0); data = data[8..]; }
                if (offset == uint.MaxValue) offset = I64(data, 0);
            }
            if (stored != length || length < 0 || offset < 0 || offset >= end) throw Invalid();
            entries.Add(new(name[prefix.Length..], offset, length, nameBytes, descriptor));
            directory = directory[(46 + nameBytes + extraBytes + U16(directory, 32))..];
        }
        entries.Sort(static (a, b) => a.Offset.CompareTo(b.Offset));
        var records = new Dictionary<string, Record>(entries.Count, StringComparer.Ordinal);
        long previous = -1;
        for (int i = 0; i < entries.Count; i++)
        {
            Entry item = entries[i];
            long next = i + 1 == entries.Count ? end : entries[i + 1].Offset;
            // Each uncompressed storage ends just before the descriptor for this record.
            long payload = checked(next - item.DescriptorBytes - item.Length);
            long extra = checked(payload - item.Offset - 30 - item.NameBytes);
            if (extra < 0 || extra > ushort.MaxValue ||
                !records.TryAdd(item.Name, new(payload, item.Length) { PreviousPayloadEnd = previous }))
                throw Invalid();
            previous = checked(payload + item.Length);
        }
        return records;
    }

    private static ReadOnlySpan<byte> Zip64(ReadOnlySpan<byte> extra)
    {
        while (extra.Length >= 4)
        {
            int length = U16(extra, 2);
            if (U16(extra, 0) == 1) return extra.Slice(4, length);
            extra = extra[(4 + length)..];
        }
        throw Invalid();
    }

    private static ushort U16(ReadOnlySpan<byte> data, int index) => BinaryPrimitives.ReadUInt16LittleEndian(data[index..]);
    private static uint U32(ReadOnlySpan<byte> data, int index) => BinaryPrimitives.ReadUInt32LittleEndian(data[index..]);
    private static long I64(ReadOnlySpan<byte> data, int index) => BinaryPrimitives.ReadInt64LittleEndian(data[index..]);
    private static InvalidDataException Invalid() => new("Expected an uncompressed torch.save tensor checkpoint.");
}
