using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using InfiniteGPU.Compute.Models;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed partial class HubTransferTests
{
    private const long MatrixBytes = 90L << 30;
    private const int MatrixRows = 32768;
    private const long RowBytes = MatrixBytes / MatrixRows;

    [Theory]
    [InlineData("BF16", 1_474_560)]
    [InlineData("Q4_K", 5_242_880)]
    [InlineData("F32", 737_280)]
    public async Task NinetyGiBMatrixIsPricedInFourQuartersAndReadAtTheLastRows(string encoding, int columns)
    {
        var source = encoding switch
        {
            "F32" => await LargeZip64(columns),
            "Q4_K" => await LargeGguf(columns),
            _ => LargeSafeTensors(columns)
        };
        Assert.Equal(MatrixBytes, source.Length);
        Assert.Equal([MatrixRows, (long)columns], GgmlRows.Logical(source).Dimensions);
        long end = source.Offset + source.Length;
        for (int i = 0; i < 4; ++i)
        {
            var quarter = TensorWindow.Inputs(source.Dimensions, columns, i * (columns / 4), columns / 4).Select(source);
            TensorSource.Validate(quarter, end);
            Assert.Equal(MatrixBytes / 4, quarter.Length);
            Assert.Equal(source.Offset + i * (RowBytes / 4), quarter.Offset);
            Assert.Equal(RowBytes, quarter.SourceLayout!.Stride);
            Assert.Equal(MatrixRows, quarter.SourceLayout.StrideRows);
        }

        // Use the real headers and a virtual response body. Test the final
        // aligned block of 64 rows without ever allocating a gigantic array.
        const int rows = 64;
        var window = TensorWindow.Inputs(source.Dimensions, columns, columns - 256, 256);
        var view = (window with { FirstRow = MatrixRows - rows, Rows = rows }).Select(source);
        long width = RowBytes * 256 / columns;
        await ReadWideColumns(view, end, end - (rows - 1) * RowBytes - width, rows, RowBytes, width);
    }

    private static WeightSlice LargeSafeTensors(int columns)
    {
        var header = JsonSerializer.SerializeToUtf8Bytes(new
        {
            matrix = new { dtype = "BF16", shape = new[] { MatrixRows, columns }, data_offsets = new[] { 0L, MatrixBytes } }
        });
        var index = new Dictionary<string, WeightSlice>();
        SafeTensorArchive.ParseHeader(index, "model.safetensors", header, 8 + header.Length + MatrixBytes);
        return index["matrix"];
    }

    private static async Task<WeightSlice> LargeGguf(int columns)
    {
        var directory = new byte[64];
        using (var writer = new BinaryWriter(new MemoryStream(directory)))
        {
            writer.Write(6L);
            writer.Write("matrix"u8);
            writer.Write(2);
            writer.Write((long)columns);
            writer.Write((long)MatrixRows);
            writer.Write((uint)GgmlType.Q4_K);
            writer.Write(0L);
        }
        using var reader = new GgufReader(0, directory.Length, (position, bytes, _) =>
        {
            directory.AsMemory((int)position, bytes.Length).CopyTo(bytes);
            return Task.CompletedTask;
        }, default);
        var (index, _) = await GgufHeader.DirectoryAsync(reader, 1, 32, directory.Length + MatrixBytes, default);
        var item = Assert.Single(index);
        Assert.Equal(directory.Length, item.Offset);
        return new(item.Name, "model.gguf", item.Offset, item.Length, "U8", [MatrixRows, RowBytes]) { Ggml = item.Type };
    }

    private static async Task<WeightSlice> LargeZip64(int columns)
    {
        // Only the four metadata ranges consumed by the torch.save reader
        // are backed by memory. A payload read during inspection fails.
        using var pickle = new MemoryStream();
        using (var writer = new BinaryWriter(pickle, Encoding.UTF8, true))
        {
            writer.Write(new byte[] { 0x80, 2 });
            writer.Write("}("u8);
            Text("matrix"u8);
            writer.Write("ctorch._utils\n_rebuild_tensor\n(("u8);
            Text("storage"u8);
            writer.Write("ctorch\nFloatStorage\n"u8);
            Text("0"u8);
            Text("cpu"u8);
            writer.Write(new byte[] { 0x8a, 8 });
            writer.Write(MatrixBytes / 4);
            writer.Write("tQK\0(J"u8);
            writer.Write(MatrixRows);
            writer.Write("J"u8);
            writer.Write(columns);
            writer.Write("t(J"u8);
            writer.Write(columns);
            writer.Write("K\u0001ttRu."u8);

            void Text(ReadOnlySpan<byte> value)
            {
                writer.Write("X"u8);
                writer.Write(value.Length);
                writer.Write(value);
            }
        }
        const string meta = "archive/data.pkl", storage = "archive/data/0";
        long descriptor = 30 + meta.Length;
        long record = descriptor + pickle.Length;
        long payload = record + 30 + storage.Length + 20;
        long start = payload + MatrixBytes;
        var index = new byte[46 + meta.Length + 46 + storage.Length + 20];
        Entry(index, meta, 0, (uint)pickle.Length);
        var second = index.AsSpan(46 + meta.Length);
        Entry(second, storage, (uint)record, uint.MaxValue);
        BinaryPrimitives.WriteUInt16LittleEndian(second[30..], 20);
        BinaryPrimitives.WriteUInt32LittleEndian(second[^20..], 0x00100001);
        BinaryPrimitives.WriteInt64LittleEndian(second[^16..], MatrixBytes);
        BinaryPrimitives.WriteInt64LittleEndian(second[^8..], MatrixBytes);
        var archive = await ReadVirtualZip64(pickle.ToArray(), descriptor, start, index, 2);
        var item = Assert.Single(archive.Weights);
        Assert.Equal(payload, item.Offset);
        return item;
    }

    [Theory]
    [InlineData(-63, 16)]
    [InlineData(0, 24)]
    [InlineData(1, 24)]
    [InlineData(1, 0)]
    public async Task TorchStorageDescriptorDependsOnLocalHeaderAndFlags(int delta, int descriptorBytes)
    {
        // Use the ordinary two-tensor fixture for the state dictionary. Only the
        // central directory needs to describe the virtual gap before these tensors.
        var file = Path.Combine(Directory.CreateDirectory(_directory).FullName, "small.bin");
        SpatialTensorArchive.Write(file,
        [
            new(new("first", file, 0, 48, "F32", [12]), new byte[48]),
            new(new("last", file, 0, 16, "F32", [4]), new byte[16])
        ]);
        using var small = ZipFile.OpenRead(file);
        using var pickle = new MemoryStream();
        using (var stream = small.GetEntry("archive/data.pkl")!.Open()) await stream.CopyToAsync(pickle);

        const string meta = "archive/data.pkl", gap = "archive/padding";
        const string first = "archive/data/0", last = "archive/data/1", empty = "archive/empty";
        long secondHeader = (long)uint.MaxValue + delta;
        long firstHeader = secondHeader - 128;
        long end = secondHeader + 64 + 16 + descriptorBytes;
        int extra = secondHeader >= uint.MaxValue ? 12 : 0;
        var directory = new byte[4 * 46 + meta.Length + gap.Length + first.Length + last.Length + extra +
            (descriptorBytes == 0 ? 46 + empty.Length : 0)];
        var member = directory.AsSpan();
        Entry(member, meta, 0, (uint)pickle.Length);
        member = member[(46 + meta.Length)..];
        uint gapHeader = checked((uint)(64 + pickle.Length));
        if (descriptorBytes == 0)
        {
            // An empty torch.save record does not emit a data descriptor even
            // when bit 3 is set. Place it before the gap, without any padding.
            Entry(member, empty, gapHeader, 0, true);
            member = member[(46 + empty.Length)..];
            gapHeader += 30 + (uint)empty.Length;
        }
        Entry(member, gap, gapHeader, checked((uint)(firstHeader - 1024)));
        member = member[(46 + gap.Length)..];
        Entry(member, first, (uint)firstHeader, 48, true);
        member = member[(46 + first.Length)..];
        Entry(member, last, (uint)Math.Min(secondHeader, uint.MaxValue), 16, descriptorBytes != 0);
        if (extra != 0)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(member[30..], 12);
            var wide = member[(46 + last.Length)..];
            BinaryPrimitives.WriteUInt32LittleEndian(wide, 0x00080001);
            BinaryPrimitives.WriteInt64LittleEndian(wide[4..], secondHeader);
        }
        var archive = await ReadVirtualZip64(pickle.ToArray(), 64, end, directory, descriptorBytes == 0 ? 5 : 4);
        var weights = archive.Weights.ToDictionary(t => t.Name);
        Assert.Equal(firstHeader + 64, weights["first"].Offset);
        Assert.Equal(secondHeader + 64, weights["last"].Offset);
        Assert.Equal(firstHeader + 64 + 48, weights["last"].PreviousPayloadEnd);
    }

    private static async Task<TorchCheckpoint.Index> ReadVirtualZip64(byte[] pickle, long offset, long start,
        byte[] index, int count)
    {
        var tail = new byte[98];
        BinaryPrimitives.WriteUInt32LittleEndian(tail, 0x06064b50);
        BinaryPrimitives.WriteInt64LittleEndian(tail.AsSpan(4), 44);
        BinaryPrimitives.WriteInt64LittleEndian(tail.AsSpan(24), count);
        BinaryPrimitives.WriteInt64LittleEndian(tail.AsSpan(32), count);
        BinaryPrimitives.WriteInt64LittleEndian(tail.AsSpan(40), index.Length);
        BinaryPrimitives.WriteInt64LittleEndian(tail.AsSpan(48), start);
        BinaryPrimitives.WriteUInt32LittleEndian(tail.AsSpan(56), 0x07064b50);
        BinaryPrimitives.WriteInt64LittleEndian(tail.AsSpan(64), start + index.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(tail.AsSpan(72), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(tail.AsSpan(76), 0x06054b50);
        var metadata = new Dictionary<long, byte[]>
        {
            [0] = [0x50, 0x4b, 3, 4], [offset] = pickle, [start] = index, [start + index.Length] = tail
        };
        var archive = await TorchCheckpoint.DescribeAsync("pytorch_model.bin", start + index.Length + tail.Length,
            4096, (position, bytes, _) =>
            {
                var part = metadata[position];
                Assert.Equal(bytes.Length, part.Length);
                part.CopyTo(bytes);
                return Task.CompletedTask;
            }, default);
        Assert.True(archive.HasTensorRanges);
        return archive;
    }

    private static void Entry(Span<byte> entry, string name, uint offset, uint size, bool descriptor = false)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(entry, 0x02014b50);
        if (descriptor) BinaryPrimitives.WriteUInt16LittleEndian(entry[8..], 8);
        BinaryPrimitives.WriteUInt32LittleEndian(entry[20..], size);
        BinaryPrimitives.WriteUInt32LittleEndian(entry[24..], size);
        BinaryPrimitives.WriteUInt16LittleEndian(entry[28..], (ushort)name.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(entry[42..], offset);
        Encoding.UTF8.GetBytes(name, entry[46..]);
    }
}
