using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Storage;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed partial class HubTransferTests
{
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task OnlyVerifiedContiguousTorchZip64ShardsAllowTensorRanges(bool wide, bool transpose)
    {
        var fixture = RankFixture.From(RankFixture.Create(24, false, false).Model.Config with { Dtype = "float32" });
        var path = Path.Combine(Directory.CreateDirectory(_directory).FullName, "pytorch_model.bin");
        var entries = fixture.Weights.Select(t => new SpatialTensorArchive.Entry(t,
            fixture.File.AsSpan((int)t.Offset, (int)t.Length).ToArray(),
            transpose && t.Name.EndsWith(".down_proj.weight", StringComparison.Ordinal) ? [1, t.Dimensions[0]] : null));
        SpatialTensorArchive.Write(path, entries.ToArray());
        var archive = await File.ReadAllBytesAsync(path);
        if (wide) archive = WithZip64Directory(archive);
        var config = JsonSerializer.SerializeToUtf8Bytes(fixture.Model.Config, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        });
        var handler = new Handler((req, _, _) =>
        {
            var uri = req.RequestUri!.AbsolutePath;
            if (uri.StartsWith("/api/", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new
                    {
                        sha = fixture.Model.Commit,
                        siblings = new[]
                        {
                            new { rfilename = "config.json", size = config.Length },
                            new { rfilename = "tokenizer.json", size = 100 },
                            new { rfilename = "pytorch_model.bin", size = archive.Length }
                        }
                    })
                });
            if (uri.EndsWith("/config.json", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(config) });
            Assert.EndsWith("/pytorch_model.bin", uri, StringComparison.Ordinal);
            return Task.FromResult(Slice(req, archive));
        });
        using var hub = new HubClient(handler);
        var revision = await hub.ResolveAsync(fixture.Model.Repository, fixture.Model.Commit, default);
        var worker = JsonSerializer.Deserialize<HubRevision>(JsonSerializer.SerializeToUtf8Bytes(revision))!;
        Assert.False(worker.HasNativeRows);
        Assert.Equal(wide && !transpose, worker.HasTensorRanges);
        var source = Assert.Single(worker.Sources!);
        Assert.NotNull(source.CheckpointHeader);
        var stage = fixture.Rank(1) with { Config = worker.Config };
        handler.Requests.Clear();
        if (!worker.HasTensorRanges)
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => hub.ReadManifestAsync(worker, stage, default));
            var forged = worker with { Sources = [source with { TorchRows = true }] };
            await Assert.ThrowsAsync<InvalidDataException>(() => hub.ReadManifestAsync(forged, stage, default));
            var unsliced = await hub.ReadManifestAsync(worker, stage with { Layers = new(0, 2) }, default);
            Assert.Equal(fixture.Weights.Length, unsliced.Weights.Length);
            Assert.Empty(handler.Requests);
            return;
        }

        var manifest = await hub.ReadManifestAsync(worker, stage, default);
        Assert.Empty(handler.Requests);
        var expected = fixture.Expected(stage.Layers.Slice!);
        using var cache = new TensorCache(Path.Combine(_directory, "cache"), Memory);
        var transfer = await cache.FetchAsync(hub, manifest, Memory, default);
        Assert.Equal(expected.Sum(x => x.Value.LongLength), transfer.NetworkBytes);
        Assert.Equal(transfer.NetworkBytes, handler.Requests.Sum(r => r.To - r.From + 1));
        foreach (var (name, payload) in expected)
            Assert.Equal(payload, await File.ReadAllBytesAsync(cache.Resolve(name).File));

        var all = await cache.ManifestAsync(hub, worker, stage with { Layers = new(0, 2) }, default);
        await cache.FetchAsync(hub, all, Memory, default);
        handler.Requests.Clear();
        var another = fixture.Rank(2) with { Config = worker.Config };
        var projected = await cache.ManifestAsync(hub, worker, another, default);
        var output = Directory.CreateDirectory(Path.Combine(_directory, "from-full")).FullName;
        var warm = await cache.StageHubAsync(hub, projected, Memory, output, default);
        Assert.Empty(handler.Requests);
        Assert.Equal(warm.AssignedBytes, warm.ReusedBytes);
        await AssertArchiveAsync(fixture.Expected(another.Layers.Slice!), output);

        var old = worker with { Sources = [source with { TorchRows = false }] };
        await Assert.ThrowsAsync<InvalidDataException>(() => cache.FetchAsync(hub, manifest with { Revision = old }, Memory, default));
        var damaged = source.CheckpointHeader.ToArray();
        damaged[^1] ^= 0x40;
        var invalid = worker with { Sources = [source with { CheckpointHeader = damaged }] };
        await Assert.ThrowsAsync<InvalidDataException>(() => hub.ReadManifestAsync(invalid, stage, default));

        // A pre-fix index is keyed by repository, commit and assignment only. A
        // larger archive must miss both caches and re-check its own pinned tape.
        var wideSource = worker with { Sources = [source with { Bytes = 5L << 30 }] };
        await Assert.ThrowsAsync<InvalidDataException>(() => cache.ManifestAsync(hub, wideSource, another, default));
        await Assert.ThrowsAsync<InvalidDataException>(() => cache.FetchAsync(hub,
            manifest with { Revision = wideSource }, Memory, default, cachedOnly: true));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public void Zip64ReaderRequirementIsDerivedFromPinnedDecoderSourcesOnly()
    {
        var original = Fixture().Manifest.Revision;
        Assert.False(original.RequiresZip64Reader);
        var file = new PipelineFile("pytorch_model-00001-of-00002.bin", "pytorch_model-00001-of-00002.bin",
            3L << 30, null) { TorchRows = true };
        var other = file with { Name = "pytorch_model-00002-of-00002.bin", Remote = "pytorch_model-00002-of-00002.bin" };
        var split = original with { Sharded = true, Sources = [file, other] };
        Assert.False(split.RequiresZip64Reader);
        var large = split with { Sources = [file, other with { Bytes = 5L << 30, TorchRows = false }] };
        Assert.True(large.RequiresZip64Reader);
        var stored = JsonSerializer.SerializeToElement(large, JsonSerializerOptions.Web);
        Assert.False(stored.TryGetProperty("requiresZip64Reader", out _));
        Assert.True(stored.Deserialize<HubRevision>(JsonSerializerOptions.Web)!.RequiresZip64Reader);
        var safe = large with { Sources = [new("model.safetensors", "model.safetensors", 6L << 30, null)] };
        Assert.False(safe.RequiresZip64Reader);
    }

    [Fact]
    public async Task TorchStorageDescriptorFixIsolatesOlderCompactedStages()
    {
        var (bundle, _, _, _, _, _) = EncoderFixture("bert");
        var range = new LayerRange(0, 1);
        Assert.Equal(1, await Stage("old", uint.MaxValue, 1));
        Assert.Equal(1, await Stage("corrected", 5L << 30, 2));
        Assert.Equal(0, await Stage("warm", 5L << 30, 2));
        Assert.Equal(0, await Stage("small", uint.MaxValue, 1));

        async Task<long> Stage(string root, long length, byte marker)
        {
            string directory = Directory.CreateDirectory(Path.Combine(_directory, root)).FullName;
            string path = Path.Combine(directory, "model.safetensors");
            var selected = bundle with { Files = [new("source.pt", "pytorch_model.bin", length, null)] };
            long read = await TensorCache.StagePipelineAsync(_directory, Memory, selected, range, directory,
                async ct =>
                {
                    await File.WriteAllBytesAsync(path, new[] { marker }, ct);
                    return 1;
                }, default);
            Assert.Equal(new[] { marker }, await File.ReadAllBytesAsync(path));
            return read;
        }
    }

    private static byte[] WithZip64Directory(byte[] archive)
    {
        var trailer = archive.AsSpan(archive.Length - 22);
        int entries = BinaryPrimitives.ReadUInt16LittleEndian(trailer[10..]);
        var result = new byte[archive.Length + 76];
        archive.AsSpan(0, archive.Length - trailer.Length).CopyTo(result);
        var end = result.AsSpan(result.Length - 98);
        BinaryPrimitives.WriteUInt32LittleEndian(end, 0x06064b50);
        BinaryPrimitives.WriteInt64LittleEndian(end[4..], 44);
        BinaryPrimitives.WriteUInt32LittleEndian(end[12..], 0x002d002d);
        BinaryPrimitives.WriteInt64LittleEndian(end[24..], entries);
        BinaryPrimitives.WriteInt64LittleEndian(end[32..], entries);
        BinaryPrimitives.WriteInt64LittleEndian(end[40..], BinaryPrimitives.ReadUInt32LittleEndian(trailer[12..]));
        BinaryPrimitives.WriteInt64LittleEndian(end[48..], BinaryPrimitives.ReadUInt32LittleEndian(trailer[16..]));
        BinaryPrimitives.WriteUInt32LittleEndian(end[56..], 0x07064b50);
        BinaryPrimitives.WriteInt64LittleEndian(end[64..], archive.Length - trailer.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(end[72..], 1);
        trailer.CopyTo(end[76..]);
        return result;
    }
}
