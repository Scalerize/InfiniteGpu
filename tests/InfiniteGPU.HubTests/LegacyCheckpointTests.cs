using System.Buffers.Binary;
using System.Text;
using InfiniteGPU.Compute.Models;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed class LegacyCheckpointTests
{
    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public async Task IndexReadsOnlyMetadataAndKeepsAliasedViews(int protocol)
    {
        var file = Create(protocol);
        long total = 0;
        var index = await TorchCheckpoint.DescribeAsync("unknown.bin", file.Bytes.Length, file.Header,
            (offset, bytes, _) =>
            {
                Assert.True(offset + bytes.Length <= file.Header ||
                    (offset == file.Header || offset == file.Second) && bytes.Length == sizeof(long));
                file.Bytes.AsMemory((int)offset, bytes.Length).CopyTo(bytes);
                total += bytes.Length;
                return Task.CompletedTask;
            }, CancellationToken.None);
        Assert.Null(index.Description);
        Assert.Equal(file.Header + 2 * sizeof(long), total);
        Assert.Equal(3, index.Weights.Length);
        var shared = Assert.Single(index.Weights, w => w.Name == "shared");
        var alias = Assert.Single(index.Weights, w => w.Name == "alias");
        var other = Assert.Single(index.Weights, w => w.Name == "other");
        Assert.Equal(file.Header + sizeof(long), shared.Offset);
        Assert.Equal(4 * sizeof(float), shared.Length);
        Assert.Equal(shared.Offset + sizeof(float), alias.Offset);
        Assert.Equal(2 * sizeof(float), alias.Length);
        Assert.Equal(-1, alias.PreviousPayloadEnd);
        Assert.Equal(file.Second + sizeof(long), other.Offset);
        Assert.Equal(file.Second, other.PreviousPayloadEnd);
        Assert.Equal("F16", other.DType);
    }

    [Theory]
    [InlineData(2, 0)]
    [InlineData(2, 16)]
    [InlineData(2, 128)]
    [InlineData(4, 4096)]
    [InlineData(5, 47)]
    public async Task InspectionMayBridgeGapsButSendsOnlyMetadata(int protocol, int probe)
    {
        var file = Create(protocol);
        long total = 0;
        using var buffer = new MemoryStream();
        var index = await TorchCheckpoint.DescribeAsync("weights.bin", file.Bytes.Length, file.Header,
            (offset, data, _) =>
            {
                file.Bytes.AsMemory((int)offset, data.Length).CopyTo(data);
                Interlocked.Add(ref total, data.Length);
                return Task.CompletedTask;
            }, CancellationToken.None, new(4, buffer, probe));
        Assert.Equal(file.Header + 2 * sizeof(long), index.MetadataBytes);
        Assert.InRange(total, index.MetadataBytes, index.MetadataBytes + probe);
        Assert.Equal(index.MetadataBytes, buffer.Length);
        Assert.True(buffer.GetBuffer().AsSpan(0, file.Header).SequenceEqual(file.Bytes.AsSpan(0, file.Header)));
        buffer.Position = 0;
        var replay = await TorchCheckpoint.DescribeAsync("weights.bin", file.Bytes.Length, file.Header,
            (_, data, token) => buffer.ReadExactlyAsync(data, token).AsTask(), CancellationToken.None);
        Assert.Equal(buffer.Length, buffer.Position);
        Assert.Equal(index.Weights.Select(x => (x.Name, x.Offset, x.Length, x.DType)),
            replay.Weights.Select(x => (x.Name, x.Offset, x.Length, x.DType)));
    }

    [Theory]
    [InlineData("first-count")]
    [InlineData("last-count")]
    public async Task InspectionAlsoVerifiesCountsInPrefetchedRanges(string error)
    {
        var file = Create(4, error);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            TorchCheckpoint.DescribeAsync("weights.bin", file.Bytes.Length, file.Header, (offset, data, _) =>
            {
                file.Bytes.AsMemory((int)offset, data.Length).CopyTo(data);
                return Task.CompletedTask;
            }, CancellationToken.None, new(4, null, 64 << 10)));
    }

    [Fact]
    public async Task EnforcesBoundAndHonorsCancellationBetweenHeaderReads()
    {
        var file = Create(2);
        await Assert.ThrowsAsync<InvalidDataException>(() => Parse(file.Bytes, file.Header - 1));
        using var source = new CancellationTokenSource();
        int calls = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            TorchCheckpoint.ReadAsync("file.bin", file.Bytes.Length, file.Header, (offset, buffer, _) =>
            {
                file.Bytes.AsMemory((int)offset, buffer.Length).CopyTo(buffer);
                if (++calls == 3) source.Cancel();
                return Task.CompletedTask;
            }, source.Token));
        Assert.Equal(3, calls);
    }

    [Theory]
    [InlineData("magic")]
    [InlineData("version")]
    [InlineData("endian")]
    [InlineData("type")]
    [InlineData("global")]
    [InlineData("storage-view")]
    [InlineData("alias-count")]
    [InlineData("key-order")]
    [InlineData("key-repeat")]
    [InlineData("first-count")]
    [InlineData("last-count")]
    [InlineData("frame")]
    [InlineData("truncated")]
    [InlineData("trailing")]
    public async Task RejectsInconsistentOrNonTensorObjects(string error)
    {
        var file = Create(4, error);
        await Assert.ThrowsAsync<InvalidDataException>(() => Parse(file.Bytes, file.Bytes.Length));
    }

    private static Task<WeightSlice[]> Parse(byte[] bytes, int limit) =>
        TorchCheckpoint.ReadAsync("file.bin", bytes.Length, limit, (offset, buffer, _) =>
        {
            bytes.AsMemory((int)offset, buffer.Length).CopyTo(buffer);
            return Task.CompletedTask;
        }, CancellationToken.None);

    private sealed record Archive(byte[] Bytes, int Header, int Second);

    private static Archive Create(int protocol, string error = "")
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        Value(() => writer.Write(new byte[] { 0x8a, 10, 0x6c, 0xfc, 0x9c, 0x46, 0xf9, 0x20, 0x6a, 0xa8, 0x50, 0x19 }));
        Value(() => Number(error == "version" ? 1000 : 1001));
        Value(() =>
        {
            writer.Write("}("u8);
            Text("protocol_version");
            Number(1001);
            Text("little_endian");
            writer.Write((byte)(error == "endian" ? 0x89 : 0x88));
            Text("type_sizes");
            writer.Write("}("u8);
            Text("short");
            Number(2);
            Text("int");
            Number(error == "type" ? 2 : 4);
            Text("long");
            Number(8);
            writer.Write("uu"u8);
        });
        Value(() =>
        {
            writer.Write("}("u8);
            View("other", "201", "HalfStorage", 8, 0, 8);
            View("shared", "180", "FloatStorage", 4, 0, 4);
            View("alias", "180", "FloatStorage", error == "alias-count" ? 5 : 4, 1, 2);
            writer.Write("u"u8);
        });
        Value(() =>
        {
            writer.Write("]("u8);
            Text(error == "key-order" ? "201" : "180");
            Text(error is "key-order" or "key-repeat" ? "180" : "201");
            writer.Write("e"u8);
        });
        int header = (int)stream.Position;
        writer.Write(error == "first-count" ? 3L : 4L);
        writer.Write(new byte[4 * sizeof(float)]);
        int second = (int)stream.Position;
        writer.Write(error == "last-count" ? 9L : 8L);
        writer.Write(new byte[8 * sizeof(ushort)]);
        if (error == "truncated") stream.SetLength(stream.Length - 1);
        if (error == "trailing") writer.Write((byte)0);
        var bytes = stream.ToArray();
        if (error == "magic") bytes[15] ^= 0xff;
        if (error == "frame") BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(3), 12);
        return new(bytes, header, second);

        void Value(Action write)
        {
            writer.Write((byte)0x80);
            writer.Write((byte)protocol);
            if (protocol >= 4)
            {
                writer.Write((byte)0x95);
                writer.Write(0L);
            }
            int start = (int)stream.Position;
            write();
            writer.Write("."u8);
            if (protocol >= 4)
                BinaryPrimitives.WriteInt64LittleEndian(stream.GetBuffer().AsSpan(start - 8), stream.Position - start);
        }

        void Number(int value)
        {
            writer.Write("M"u8);
            writer.Write((ushort)value);
        }

        void Text(string text)
        {
            var data = Encoding.ASCII.GetBytes(text);
            if (protocol >= 4)
            {
                writer.Write((byte)0x8c);
                writer.Write(checked((byte)data.Length));
            }
            else
            {
                writer.Write("X"u8);
                writer.Write(data.Length);
            }
            writer.Write(data);
        }

        void View(string tensor, string key, string kind, int size, int first, int count)
        {
            Text(tensor);
            writer.Write(error == "global" ? "cunknown\ncallable\n(("u8 : "ctorch._utils\n_rebuild_tensor\n(("u8);
            Text("storage");
            writer.Write(Encoding.ASCII.GetBytes($"ctorch\n{kind}\n"));
            Text(key);
            Text("cpu");
            Number(size);
            writer.Write(error == "storage-view" ? ")tQ"u8 : "NtQ"u8);
            Number(first);
            Number(count);
            writer.Write((byte)0x85);
            Number(1);
            writer.Write((byte)0x85);
            writer.Write("tR"u8);
        }
    }
}
