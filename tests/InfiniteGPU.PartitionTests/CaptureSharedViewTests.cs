using System.Security.Cryptography;
using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Desktop.Services.Partitioning;
using Xunit;

namespace InfiniteGPU.PartitionTests;

public sealed class CaptureSharedViewTests
{
    private const long Start = (1L << 33) + 128;
    private const string Remote = "pytorch_model.bin";
    private static WeightSlice Table(string name) => new(name, Remote, Start, 48, "F32", [3, 4]);

    private static SnapshotShard Shard(params WeightSlice[] views)
    {
        var storage = new CaptureStorage(views, Start + 1024, 512, 1 << 20);
        return new("state-00000.safetensors", Remote, storage.LogicalBytes, storage.Header) { Storage = storage };
    }

    private static JsonElement Descriptor(SnapshotShard shard)
    {
        var snapshot = new CheckpointSnapshot(new("local/table", "", null), new string('a', 40), "",
            "transformers", "{}"u8.ToArray(), [shard]);
        var request = LibrarySource.Request(LibrarySource.Describe(snapshot, null, null));
        using var document = JsonDocument.Parse(request);
        return document.RootElement.GetProperty("source").GetProperty("externalWeights")[0].Clone();
    }

    [Fact]
    public void SenderReportsExactTiesInDirectoryOrderWithoutRewritingTheCheckpoint()
    {
        var shard = Shard(Table("z"), Table("u"), Table("s"), Table("a"),
            Table("b") with { Dimensions = [4, 3] }, Table("t") with { Offset = Start + 48 });
        var storage = shard.Storage!;
        var header = shard.Header.ToArray();
        var proof = Descriptor(shard).GetProperty("sharedViews");
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(header)), proof.GetProperty("headerSha256").GetString());
        Assert.Equal("[[0,2],[0,3],[0,4]]", proof.GetProperty("pairs").GetRawText());
        Assert.Equal(header, shard.Header);
        Assert.Equal(6, storage.Logical.Count);
        Assert.Equal(6, storage.Physical.Count);
        Assert.Equal(Start, storage.Resolve("z").Tensor.Offset);
        Assert.NotEqual(storage.Logical["a"].Offset, storage.Logical["z"].Offset);
    }

    [Fact]
    public void ShapeDtypePositionFileAndLayoutAreIndependentRequirements()
    {
        var first = Table("a");
        var other = Table("b");
        foreach (var second in new[]
        {
            other with { Offset = Start + 4 },
            other with { Offset = Start + 48 },
            other with { Dimensions = [4, 3] },
            other with { DType = "I32" },
            other with { File = "other.bin" },
            other with { SourceLayout = new(true, null, -1) }
        })
            Assert.False(Descriptor(Shard(first, second)).TryGetProperty("sharedViews", out _));
        // A virtual directory already rejects any overlap between chunked tensors.
        Assert.Throws<InvalidDataException>(() => Shard(first,
            other with { SourceLayout = new(false, [new(Start, 24), new(Start + 48, 24)], -1) }));
        // Even identical dense directories do not attest a physical alias.
        Assert.False(Descriptor(Shard(first, other) with { Storage = null }).TryGetProperty("sharedViews", out _));
    }

    [Fact]
    public void AProofCannotBeMovedToAnotherFileOrModifiedHeader()
    {
        var shard = Shard(Table("a"), Table("b"));
        Assert.Throws<InvalidDataException>(() => Descriptor(shard with { Remote = "other.bin" }));
        Assert.Throws<InvalidDataException>(() => Descriptor(shard with { Bytes = shard.Bytes + 1 }));
        shard.Header[^1] ^= 1;
        Assert.Throws<InvalidDataException>(() => Descriptor(shard));
    }
}
