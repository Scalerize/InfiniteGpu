using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Storage;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed partial class HubTransferTests
{
    [Theory]
    [InlineData(24, false, true)]
    [InlineData(396, true, false)]
    public async Task PrivateRanksReuseVerifiedWholeMatricesWithoutDuplicatingTheCache(int width, bool mixed, bool tied)
    {
        var fixture = RankFixture.Create(width, mixed, tied);
        var handler = new Handler((req, _, _) => Task.FromResult(Slice(req, fixture.File)));
        using var hub = new HubClient(handler);
        using var cache = new TensorCache(_directory, Memory);
        var all = fixture.Rank(0) with { Layers = new(0, 2) };
        var full = await cache.ManifestAsync(hub, fixture.Model, all, default);
        await cache.FetchAsync(hub, full, Memory, default, recordProvider: true);
        var files = Directory.GetFiles(_directory, "*.tensor").Order().ToArray();
        foreach (int i in new[] { 1, 0, 2 })
        {
            var stage = fixture.Rank(i);
            var expected = fixture.Expected(stage.Layers.Slice!);
            handler.Requests.Clear();
            var rank = await cache.ManifestAsync(hub, fixture.Model, stage, default);
            var path = Directory.CreateDirectory(Path.Combine(_directory, $"stage-{i}")).FullName;
            var progress = new List<long>();
            var transfer = await cache.StageHubAsync(hub, rank, Memory, path, default, progress: progress.Add);
            Assert.Empty(handler.Requests);
            Assert.Equal(0, transfer.NetworkBytes);
            Assert.Equal(0, transfer.DownloadedBytes);
            Assert.Equal(transfer.AssignedBytes, transfer.ReusedBytes);
            Assert.Equal(transfer.AssignedBytes, progress[^1]);
            Assert.Equal(files, Directory.GetFiles(_directory, "*.tensor").Order());
            Assert.Single(Directory.GetFiles(_directory, "*.index"));
            Assert.Single(Directory.GetFiles(_directory, "*.layout"));
            await AssertArchiveAsync(expected, path);
        }

        // A different pinned revision may expose identically shaped matrices.
        // Its first assignment still needs independent reads, even if the
        // resulting hashes ultimately alias existing files.
        var other = fixture.Model with { Commit = new string('d', 40) };
        var cold = await hub.ReadManifestAsync(other, fixture.Rank(1), default);
        var separate = Directory.CreateDirectory(Path.Combine(_directory, "other")).FullName;
        handler.Requests.Clear();
        var result = await cache.StageHubAsync(hub, cold, Memory, separate, default);
        Assert.NotEmpty(handler.Requests);
        Assert.Equal(0, result.ReusedBytes);
        Assert.Equal(result.AssignedBytes, result.DownloadedBytes);
        Assert.Equal(result.NetworkBytes, handler.Requests.Sum(r => r.To - r.From + 1));
    }

    [Fact]
    public async Task CorruptionOutsideAViewRecoversOnlyTheAssignedBytesAfterCancellation()
    {
        var fixture = RankFixture.Create(24, false, false);
        using var cancel = new CancellationTokenSource();
        bool interrupt = false;
        var handler = new Handler((req, _, ct) =>
        {
            if (interrupt)
            {
                cancel.Cancel();
                return Task.FromCanceled<HttpResponseMessage>(ct);
            }
            return Task.FromResult(Slice(req, fixture.File));
        });
        using var hub = new HubClient(handler);
        using var cache = new TensorCache(_directory, Memory);
        var full = await hub.ReadManifestAsync(fixture.Model, fixture.Rank(0) with { Layers = new(0, 2) }, default);
        await cache.FetchAsync(hub, full, Memory, default);
        const string name = "model.layers.0.self_attn.q_proj.weight";
        string file = cache.Resolve(name).File;
        var content = await File.ReadAllBytesAsync(file);
        content[0] ^= 0x80; // The middle rank skips this row.
        await File.WriteAllBytesAsync(file, content);
        var stage = fixture.Rank(1);
        var manifest = await hub.ReadManifestAsync(fixture.Model, stage, default);
        var view = manifest.Weights.Single(w => w.Slice.Name == name).Slice;
        var output = Directory.CreateDirectory(Path.Combine(_directory, "retry")).FullName;
        handler.Requests.Clear();
        interrupt = true;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cache.StageHubAsync(hub, manifest, Memory, output, cancel.Token));
        Assert.Empty(Directory.GetFiles(output));
        Assert.Empty(Directory.GetFiles(_directory, "*.incoming"));
        Assert.False(File.Exists(file));
        Assert.Single(handler.Requests);
        interrupt = false;
        handler.Requests.Clear();
        var transfer = await cache.StageHubAsync(hub, manifest, Memory, output, default);
        Assert.Equal((view.Offset, view.Offset + view.Length - 1), Assert.Single(handler.Requests));
        Assert.Equal(view.Length, transfer.DownloadedBytes);
        Assert.Equal(view.Length, transfer.NetworkBytes);
        Assert.Equal(transfer.AssignedBytes - view.Length, transfer.ReusedBytes);
        await AssertArchiveAsync(fixture.Expected(stage.Layers.Slice!), output);
        handler.Requests.Clear();
        var repeated = Directory.CreateDirectory(Path.Combine(_directory, "repeated")).FullName;
        await cache.StageHubAsync(hub, manifest, Memory, repeated, default);
        Assert.Empty(handler.Requests);
        await AssertArchiveAsync(fixture.Expected(stage.Layers.Slice!), repeated);
    }

    private static async Task AssertArchiveAsync(Dictionary<string, byte[]> expected, string path)
    {
        var archive = new SafeTensorArchive(path);
        var data = await File.ReadAllBytesAsync(Path.Combine(path, "model.safetensors"));
        Assert.Equal(expected.Count, archive.Tensors.Count);
        foreach (var tensor in archive.Tensors)
            Assert.Equal(expected[tensor.Name], data.AsSpan((int)tensor.Offset, (int)tensor.Length).ToArray());
    }
}
