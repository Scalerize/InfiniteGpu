using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Storage;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed partial class HubTransferTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(8)]
    public async Task PrivateArchiveKeepsAWholeInteriorRangeWithinTheRemainingBudget(int connections)
    {
        var (manifest, data) = Fixture(gap: 13, layers: 6);
        long total = manifest.Weights.Sum(t => t.Slice.Length);
        long available = InteriorBytes(manifest);
        using var cache = new TensorCache(_directory, total + available);
        var handler = new Handler((req, _, _) => Task.FromResult(Slice(req, data)));
        using var hub = new HubClient(handler);
        long corrupt = 0;
        for (int pass = 0; pass < 3; pass++)
        {
            var target = Target(pass);
            var report = await cache.StageHubAsync(hub, manifest, Memory, target, default, connections: connections);
            Assert.Equal(pass == 0 ? total : total - available + corrupt, report.DownloadedBytes);
            Assert.Equal(report.DownloadedBytes, handler.Requests.Sum(r => r.To - r.From + 1));
            Assert.Equal(total - report.DownloadedBytes, report.ReusedBytes);
            Assert.Equal(available, CachedBytes());
            var published = Assert.Single(TensorCache.ProviderInventory(_directory));
            Assert.Equal(new LayerRange(1, 2), published.Layers);
            Assert.Equal(available, published.StoredBytes);
            AssertStaged(target, manifest, data);
            handler.Requests.Clear();
            if (pass == 1)
            {
                var file = new DirectoryInfo(_directory).EnumerateFiles("*.tensor").First();
                corrupt = file.Length;
                await File.WriteAllBytesAsync(file.FullName, new byte[corrupt]);
            }
        }
        var profile = Assert.Single(Directory.GetFiles(_directory, "*.provider"));
        await File.AppendAllTextAsync(profile, new string(' ', 16000));
        Assert.Equal(new LayerRange(1, 2), Assert.Single(TensorCache.ProviderInventory(_directory)).Layers);
        await File.AppendAllTextAsync(profile, new string(' ', ClusterProtocol.ControlBytes));
        Assert.Empty(TensorCache.ProviderInventory(_directory));
    }

    [Fact]
    public async Task CancellationPreservesOnlyFinishedDigestsAndNeverAdvertisesAnIncompleteModel()
    {
        var (manifest, data) = Fixture(gap: 7, layers: 6);
        long total = manifest.Weights.Sum(t => t.Slice.Length);
        long available = InteriorBytes(manifest);
        using var cache = new TensorCache(_directory, total + available);
        using var stop = new CancellationTokenSource();
        var target = Target(0);
        using var first = new HubClient(new Handler((req, _, _) =>
        {
            if (cache.Inventory(1).Length > 0) stop.Cancel();
            return Task.FromResult(Slice(req, data));
        }));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            cache.StageHubAsync(first, manifest, Memory, target, stop.Token, connections: 1));
        Assert.Empty(Directory.GetFiles(target));
        long ready = CachedBytes();
        Assert.InRange(ready, 1, available - 1);
        Assert.Empty(TensorCache.ProviderInventory(_directory));
        using var second = new HubClient(new Handler((req, _, _) => Task.FromResult(Slice(req, data))));
        var result = await cache.StageHubAsync(second, manifest, Memory, target, default);
        Assert.Equal(ready, result.ReusedBytes);
        Assert.Equal(available, CachedBytes());
        Assert.Equal(new LayerRange(1, 2), Assert.Single(TensorCache.ProviderInventory(_directory)).Layers);
        AssertStaged(target, manifest, data);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PartialPeerArchiveRequestsOnlyUncachedDigestsOnEachPass(bool repeated)
    {
        var (manifest, data) = Fixture(layers: 6);
        if (repeated)
        {
            var shared = manifest.Weights.Select(x => x.Slice).GroupBy(t => t.Length).MaxBy(g => g.Count())!;
            foreach (var slice in shared) Array.Clear(data, (int)slice.Offset, (int)slice.Length);
        }
        var sender = new PeerData(manifest, data);
        long total = manifest.Weights.Sum(t => t.Slice.Length);
        long available = InteriorBytes(manifest);
        using var cache = new TensorCache(_directory, total + available);
        long reused = 0;
        for (int pass = 0; pass < 3; pass++)
        {
            var target = Target(pass);
            await cache.StagePeerAsync(sender.Manifest, target, Memory, sender.Request, sender.Read, default);
            Assert.True(sender.Complete);
            Assert.Equal(sender.Manifest.DistinctBytes - reused, sender.Sent);
            reused = CachedBytes();
            Assert.InRange(reused, 1, available);
            if (!repeated) Assert.Equal(available, reused);
            AssertStaged(target, manifest, data);
            Assert.Empty(TensorCache.ProviderInventory(_directory)); // Peers supply no public model identity.
        }
    }

    [Fact]
    public async Task APartialLayerCanBeReusedButDoesNotQualifyForAdvertising()
    {
        var (manifest, data) = Fixture(layers: 6);
        long total = manifest.Weights.Sum(t => t.Slice.Length);
        long available = InteriorBytes(manifest) / 2 - 1;
        using var cache = new TensorCache(_directory, total + available);
        using var hub = new HubClient(new Handler((req, _, _) => Task.FromResult(Slice(req, data))));
        long reused = 0;
        for (int pass = 0; pass < 3; pass++)
        {
            var result = await cache.StageHubAsync(hub, manifest, Memory, Target(pass), default);
            Assert.Equal(reused, result.ReusedBytes);
            Assert.Empty(TensorCache.ProviderInventory(_directory));
            reused = CachedBytes();
            Assert.InRange(reused, 1, available);
        }
    }

    private static long InteriorBytes(HubManifest manifest) => manifest.Weights
        .Where(w => w.Slice.Name.StartsWith("model.layers.1.", StringComparison.Ordinal) ||
            w.Slice.Name.StartsWith("model.layers.2.", StringComparison.Ordinal))
        .Sum(w => w.Slice.Length);

    private string Target(int pass) => Directory.CreateDirectory(Path.Combine(_directory, $"stage-{pass}")).FullName;

    private long CachedBytes()
    {
        Assert.Empty(Directory.GetFiles(_directory, "*.incoming"));
        return new DirectoryInfo(_directory).EnumerateFiles("*.tensor").Sum(f => f.Length);
    }
}
