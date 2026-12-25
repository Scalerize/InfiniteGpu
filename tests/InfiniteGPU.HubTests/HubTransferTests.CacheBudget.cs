using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Storage;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed partial class HubTransferTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WarmWeightsAreReadBeforeTrimmingToTheCurrentStageBudget(bool peer)
    {
        var (manifest, data) = Fixture(gap: 13, layers: 6);
        long total = manifest.Weights.Sum(t => t.Slice.Length);
        long available = InteriorBytes(manifest);
        var sender = new PeerData(manifest, data);
        using var hub = new HubClient(new Handler((req, _, _) => Task.FromResult(Slice(req, data))));
        for (int pass = 0; pass < 3; pass++)
        {
            long room = pass == 0 ? total : available;
            using var cache = new TensorCache(_directory, total + room);
            string target = Target(pass);
            long expected = pass switch { 0 => total, 1 => 0, _ => total - available };
            if (peer)
            {
                await cache.StagePeerAsync(sender.Manifest, target, Memory, sender.Request, sender.Read, default);
                Assert.True(sender.Complete);
                Assert.Equal(expected, sender.Sent);
            }
            else
            {
                var report = await cache.StageHubAsync(hub, manifest, Memory, target, default);
                Assert.Equal(expected, report.DownloadedBytes);
                var published = Assert.Single(TensorCache.ProviderInventory(_directory));
                Assert.Equal(pass == 0 ? new LayerRange(0, 6) : new LayerRange(1, 2), published.Layers);
            }
            Assert.Equal(room, CachedBytes());
            AssertStaged(target, manifest, data);
        }
    }

    [Fact]
    public async Task PrivateArchiveLeavesNoRoomForUnrelatedWeightsAtTheStorageLimit()
    {
        var (manifest, data) = Fixture(layers: 6);
        long total = manifest.Weights.Sum(t => t.Slice.Length);
        using var cache = new TensorCache(_directory, total);
        string stale = Path.Combine(_directory, new string('A', 64) + ".tensor");
        await File.WriteAllBytesAsync(stale, new byte[123]);
        using var hub = new HubClient(new Handler((req, _, _) => Task.FromResult(Slice(req, data))));
        string target = Target(0);
        var report = await cache.StageHubAsync(hub, manifest, Memory, target, default);
        Assert.Equal(total, report.DownloadedBytes);
        Assert.Equal(0, CachedBytes());
        Assert.Empty(TensorCache.ProviderInventory(_directory));
        AssertStaged(target, manifest, data);
    }

    [Fact]
    public async Task PrivatePreallocationReclaimsOnlyEnoughSpaceAndReadsAllWarmWeights()
    {
        var (manifest, data) = Fixture(layers: 6);
        long total = manifest.Weights.Sum(t => t.Slice.Length);
        const long scratch = 512;
        using var hub = new HubClient(new Handler((req, _, _) => Task.FromResult(Slice(req, data))));
        using (var cold = new TensorCache(_directory, 2 * total))
            await cold.StageHubAsync(hub, manifest, Memory, Target(0), default);

        string target = Target(1);
        string draft = Path.Combine(_directory, $"{Guid.NewGuid():N}.incoming");
        string stale = Path.Combine(_directory, new string('A', 64) + ".tensor");
        await File.WriteAllBytesAsync(draft, new byte[333]);
        await File.WriteAllBytesAsync(stale, new byte[222]);
        long allocation = total + HubClient.CompactHeader(manifest.Weights.Select(x => x.Slice).ToArray()).Length;
        long Free(string _) => scratch + (File.Exists(Path.Combine(target, "model.safetensors")) ? 0 : allocation)
            - (File.Exists(draft) ? 333 : 0) - (File.Exists(stale) ? 222 : 0);

        using var warm = new TensorCache(_directory, 2 * total, Free);
        var report = await warm.StageHubAsync(hub, manifest, Memory, target, default, reserveBytes: scratch);
        Assert.Equal(0, report.DownloadedBytes);
        Assert.False(File.Exists(stale));
        Assert.Equal(total, CachedBytes());
        AssertStaged(target, manifest, data);
    }

    [Fact]
    public async Task ImpossibleStageDoesNotEvictAUsefulWarmCache()
    {
        var (manifest, data) = Fixture(layers: 6);
        long total = manifest.Weights.Sum(t => t.Slice.Length);
        using var hub = new HubClient(new Handler((req, _, _) => Task.FromResult(Slice(req, data))));
        using (var cold = new TensorCache(_directory, 2 * total))
            await cold.StageHubAsync(hub, manifest, Memory, Target(0), default);

        string target = Target(1);
        using var warm = new TensorCache(_directory, 2 * total, static _ => 0);
        await Assert.ThrowsAsync<IOException>(() => warm.StageHubAsync(hub, manifest, Memory, target, default));
        Assert.Equal(total, CachedBytes());
        Assert.Empty(Directory.GetFiles(target));
    }

    [Fact]
    public async Task AnotherReadersFileIsNeverDeletedToReserveThePrivateArchive()
    {
        var (manifest, data) = Fixture(layers: 6);
        long total = manifest.Weights.Sum(t => t.Slice.Length);
        using var cache = new TensorCache(_directory, total);
        string stale = Path.Combine(_directory, new string('A', 64) + ".tensor");
        await File.WriteAllBytesAsync(stale, new byte[123]);
        using var hub = new HubClient(new Handler((req, _, _) => Task.FromResult(Slice(req, data))));
        string target = Target(0);
        using (var reader = File.Open(stale, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            await Assert.ThrowsAsync<IOException>(() => cache.StageHubAsync(hub, manifest, Memory, target, default));
            Assert.True(File.Exists(stale));
            Assert.Empty(Directory.GetFiles(target));
        }
        await cache.StageHubAsync(hub, manifest, Memory, target, default);
        Assert.Equal(0, CachedBytes());
        AssertStaged(target, manifest, data);
    }

    [Fact]
    public async Task ConcurrentWaitingStagesDoNotRemoveCallerDraftsOrTriggerDuplicateDownloads()
    {
        var (manifest, data) = Fixture(layers: 6);
        long total = manifest.Weights.Sum(t => t.Slice.Length);
        using var cache = new TensorCache(_directory, 2 * total);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var hub = new HubClient(new Handler(async (req, _, ct) =>
        {
            started.TrySetResult();
            await resume.Task.WaitAsync(ct);
            return Slice(req, data);
        }));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var first = cache.StageHubAsync(hub, manifest, Memory, Target(0), deadline.Token);
        await started.Task.WaitAsync(deadline.Token);
        var next = cache.StageHubAsync(hub, manifest, Memory, Target(1), deadline.Token);
        try
        {
            Assert.False(next.IsCompleted);
            Assert.Throws<InvalidOperationException>(cache.TrimToLimit);
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            var cancelled = cache.StageHubAsync(hub, manifest, Memory, Target(2), cancel.Token);
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        }
        finally { resume.TrySetResult(); }
        Assert.Equal(total, (await first).DownloadedBytes);
        Assert.Equal(0, (await next).DownloadedBytes);
        Assert.Empty(Directory.GetFiles(Target(2)));
        Assert.Equal(total, CachedBytes());
        AssertStaged(Target(0), manifest, data);
        AssertStaged(Target(1), manifest, data);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WarmDigestAliasesAreChargedOnceAcrossAdjacentLayers(bool peer)
    {
        var (manifest, data) = Fixture(layers: 6);
        long total = manifest.Weights.Sum(t => t.Slice.Length);
        const string prefix = "model.layers.";
        const string norm = ".input_layernorm.weight";
        foreach (var t in manifest.Weights.Select(x => x.Slice).Where(x => x.Name.EndsWith(norm, StringComparison.Ordinal)))
            Array.Clear(data, checked((int)t.Offset), checked((int)t.Length));
        var sender = new PeerData(manifest, data);
        long available = sender.Manifest.Weights.Where(t => t.Name.StartsWith(prefix + "1.", StringComparison.Ordinal) ||
                t.Name.StartsWith(prefix + "2.", StringComparison.Ordinal))
            .DistinctBy(t => t.Sha256).Sum(t => t.Bytes);
        Assert.True(available < InteriorBytes(manifest));
        using var hub = new HubClient(new Handler((req, _, _) => Task.FromResult(Slice(req, data))));
        for (int pass = 0; pass <= 2; pass++)
        {
            using var cache = new TensorCache(_directory, total + (pass == 0 ? total : available));
            string target = Target(pass);
            if (peer)
            {
                await cache.StagePeerAsync(sender.Manifest, target, Memory, sender.Request, sender.Read, default);
                Assert.Equal(pass switch
                {
                    0 => sender.Manifest.DistinctBytes, 1 => 0, _ => sender.Manifest.DistinctBytes - available
                }, sender.Sent);
            }
            else
            {
                var report = await cache.StageHubAsync(hub, manifest, Memory, target, default);
                long logical = available + total - sender.Manifest.DistinctBytes;
                Assert.Equal(pass switch { 0 => 0, 1 => total, _ => logical }, report.ReusedBytes);
                var published = Assert.Single(TensorCache.ProviderInventory(_directory));
                Assert.Equal(pass == 0 ? new LayerRange(0, 6) : new LayerRange(1, 2), published.Layers);
            }
            Assert.Equal(pass == 0 ? sender.Manifest.DistinctBytes : available, CachedBytes());
            AssertStaged(target, manifest, data);
        }
    }
}
