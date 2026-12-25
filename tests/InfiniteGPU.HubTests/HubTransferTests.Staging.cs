using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Storage;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed partial class HubTransferTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PrivateArchiveCanUseJustOneCopyOfTheAssignedTensors(bool cacheRoom)
    {
        var (manifest, bytes) = Fixture(gap: 19, layers: 4);
        long total = manifest.Weights.Sum(w => w.Slice.Length);
        using var cache = new TensorCache(_directory, cacheRoom ? Memory : total);
        var handler = new Handler((req, _, _) => Task.FromResult(Slice(req, bytes)));
        using var hub = new HubClient(handler);
        for (int pass = 0; pass < 2; pass++)
        {
            string target = Directory.CreateDirectory(Path.Combine(_directory, $"stage-{pass}")).FullName;
            var progress = new List<long>();
            var result = await cache.StageHubAsync(hub, manifest, Memory, target, default,
                connections: 8, progress: progress.Add);
            Assert.Equal(total, result.AssignedBytes);
            Assert.Equal(cacheRoom && pass == 1 ? 0 : total, result.DownloadedBytes);
            Assert.Equal(result.DownloadedBytes, handler.Requests.Sum(r => r.To - r.From + 1));
            Assert.Equal(total, progress[^1]);
            Assert.Equal(cacheRoom, cache.Inventory(1).Length > 0);
            Assert.Equal(cacheRoom, TensorCache.ProviderInventory(_directory).Count > 0);
            Assert.Empty(Directory.GetFiles(_directory, "*.incoming"));
            AssertStaged(target, manifest, bytes);
            handler.Requests.Clear();
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(8)]
    public async Task WarmArchiveRestoresEveryAliasAndRepairsOnlyBadGroups(int readers)
    {
        var (manifest, data) = Fixture(gap: 5, layers: 5);
        var aliases = manifest.Weights.Select(x => x.Slice).GroupBy(t => t.Length)
            .OrderByDescending(g => g.Count()).First().ToArray();
        Assert.True(aliases.Length >= 3);
        foreach (var t in aliases) data.AsSpan((int)t.Offset, (int)t.Length).Fill(17);

        var handler = new Handler((req, _, _) => Task.FromResult(Slice(req, data)));
        using var hub = new HubClient(handler);
        using var cache = new TensorCache(_directory, Memory);
        await cache.FetchAsync(hub, manifest, Memory, default);
        string file = cache.Resolve(aliases[0].Name).File;
        Assert.All(aliases, t => Assert.Equal(file, cache.Resolve(t.Name).File));
        for (int pass = 0; pass < 3; pass++)
        {
            if (pass == 1) File.WriteAllBytes(file, new byte[aliases[0].Length]);
            var target = Directory.CreateDirectory(Path.Combine(_directory, $"aliases-{pass}")).FullName;
            handler.Requests.Clear();
            var progress = new List<long>();
            var result = await cache.StageHubAsync(hub, manifest, Memory, target, default,
                connections: readers, progress: progress.Add);
            Assert.Equal(result.AssignedBytes, progress[^1]);
            Assert.True(progress.SequenceEqual(progress.Order()));
            if (pass == 1)
            {
                Assert.NotEmpty(handler.Requests);
                Assert.All(handler.Requests, r => Assert.Contains(aliases,
                    t => t.Offset == r.From && t.Length == r.To - r.From + 1));
            }
            else Assert.Empty(handler.Requests);
            AssertStaged(target, manifest, data);
        }
    }

    [Fact]
    public async Task PrivateArchiveReplacesOnlyTheCorruptRangeEvenWhenTheCacheIsFull()
    {
        var (manifest, bytes) = Fixture(layers: 4);
        var handler = new Handler((req, _, _) => Task.FromResult(Slice(req, bytes)));
        using var hub = new HubClient(handler);
        long total = manifest.Weights.Sum(w => w.Slice.Length);
        using var cache = new TensorCache(_directory, total);
        await cache.FetchAsync(hub, manifest, Memory, default);
        var bad = manifest.Weights[2].Slice;
        File.WriteAllBytes(cache.Resolve(bad.Name).File, new byte[bad.Length]);
        handler.Requests.Clear();
        var target = Directory.CreateDirectory(Path.Combine(_directory, "output")).FullName;
        var result = await cache.StageHubAsync(hub, manifest, Memory, target, default);
        Assert.Equal(bad.Length, result.DownloadedBytes);
        Assert.Equal((bad.Offset, bad.Offset + bad.Length - 1), Assert.Single(handler.Requests));
        AssertStaged(target, manifest, bytes);
    }

    [Fact]
    public async Task CancelledArchiveIsNotVisibleAndCompletedDigestsCanBeReused()
    {
        var (manifest, bytes) = Fixture(gap: 7);
        using var cache = new TensorCache(_directory, Memory);
        var target = Directory.CreateDirectory(Path.Combine(_directory, "output")).FullName;
        using var cts = new CancellationTokenSource();
        using var first = new HubClient(new Handler((req, n, ct) =>
        {
            if (n == 2) cts.Cancel();
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(Slice(req, bytes));
        }));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            cache.StageHubAsync(first, manifest, Memory, target, cts.Token, connections: 1));
        Assert.Empty(Directory.GetFiles(target));
        Assert.Empty(Directory.GetFiles(_directory, "*.incoming"));
        using var hub = new HubClient(new Handler((req, _, _) => Task.FromResult(Slice(req, bytes))));
        var result = await cache.StageHubAsync(hub, manifest, Memory, target, default);
        Assert.Equal(manifest.Weights[0].Slice.Length, result.ReusedBytes);
        AssertStaged(target, manifest, bytes);
        await Assert.ThrowsAsync<IOException>(() => cache.StageHubAsync(hub, manifest, Memory, target, default));
        AssertStaged(target, manifest, bytes);
    }

    private static void AssertStaged(string directory, HubManifest manifest, byte[] payload)
    {
        string file = Assert.Single(Directory.GetFiles(directory));
        var archive = new SafeTensorArchive(directory);
        Assert.Equal(manifest.Weights.Length, archive.Tensors.Count);
        byte[] compact = File.ReadAllBytes(file);
        foreach (var item in manifest.Weights)
        {
            var source = item.Slice;
            var stage = archive.Resolve(source.Name);
            Assert.Equal(source.Length, stage.Length);
            Assert.Equal(source.Dimensions, stage.Dimensions);
            Assert.Equal(source.DType, stage.DType);
            Assert.True(compact.AsSpan((int)stage.Offset, (int)stage.Length)
                .SequenceEqual(payload.AsSpan((int)source.Offset, (int)source.Length)));
        }
    }
}
