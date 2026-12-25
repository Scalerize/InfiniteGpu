using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Storage;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed partial class HubTransferTests
{
    [Theory]
    [InlineData(true, "phi3", true)]
    [InlineData(false, "phi3", true)]
    [InlineData(true, "llama")]
    [InlineData(false, "llama")]
    [InlineData(true, "phi3")]
    [InlineData(false, "phi3")]
    public async Task SplitGgufReadsOnlyVolumesUsedByThisAssignment(bool metadataOnly, string architecture, bool factors = false)
    {
        int count = metadataOnly ? 3 : 2;
        int extra = factors ? 2 : 0;
        string revision = new('c', 40);
        var volumes = Enumerable.Range(0, count)
            .Select(i => (Name: $"renamed.Q4_K_M-{i + 1:D5}-of-{count:D5}.gguf",
                Data: factors ? GgufWithFactors(volume: i, metadataOnly: metadataOnly) :
                    GgufFile(architecture, volume: i, metadataOnly: metadataOnly))).ToArray();
        var paths = new ConcurrentQueue<string>();
        var handler = new Handler((req, _, _) =>
        {
            string path = req.RequestUri!.AbsolutePath;
            if (path.StartsWith("/api/", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new
                    {
                        sha = revision, siblings = volumes.Reverse().Select(v =>
                            new { rfilename = $"compressed/{v.Name}", size = v.Data.Length })
                    })
                });
            var file = volumes.Single(v => path == $"/public/alias/resolve/{revision}/compressed/{v.Name}");
            paths.Enqueue(file.Name);
            return Task.FromResult(Slice(req, file.Data));
        });
        using var hub = new HubClient(handler);
        var model = await hub.ResolveAsync("public/alias/compressed", revision, default);
        model = JsonSerializer.Deserialize<HubRevision>(JsonSerializer.Serialize(model))!;
        model.Validate();
        Assert.True(model.Sharded);
        var source = Assert.IsType<GgufSource>(model.Gguf);
        Assert.Equal(count, source.Additional.Length + 1);
        Assert.Equal(38 + extra, source.TensorVolumes.Length);
        Assert.Equal(metadataOnly ? 0 : 19, source.Count + source.ExtraViews);
        Assert.Equal(architecture == "phi3" ? 6 : 0, source.Additional[^1].ExtraViews);
        var explicitModel = await hub.ResolveAsync("public/alias/compressed/" + volumes[^1].Name, revision, default);
        Assert.Equal(model.Config.Shape, explicitModel.Config.Shape);
        Assert.Equal(source.TensorVolumes, explicitModel.Gguf!.TensorVolumes);

        // A follower on the last two layers needs a single small directory, even with no local cache.
        paths.Clear();
        handler.Requests.Clear();
        var work = new Workload(16, 8, ReturnToEmbedding: true) { StreamWeights = true };
        var follower = new StageDefinition(model.Config, work, new(2, 2));
        var last = source.Additional[^1];
        var manifest = await hub.ReadManifestAsync(model, follower, default);
        Assert.Equal(volumes[^1].Name, Assert.Single(paths));
        Assert.Equal((last.TableOffset, last.DataOffset - 1), Assert.Single(handler.Requests));
        Assert.Equal(19 + extra, manifest.Weights.Length);
        Assert.All(manifest.Weights, w => Assert.Equal(GgufSource.Name(count - 1), w.Slice.File));
        paths.Clear();
        handler.Requests.Clear();
        using var cache = new TensorCache(_directory, Memory);
        var target = Directory.CreateDirectory(Path.Combine(_directory, "output")).FullName;
        var transfer = await cache.StageHubAsync(hub, manifest, Memory, target, default);
        Assert.Equal(PipelinePlanner.StoredBytes(model.Config.Shape, work, follower.Layers), transfer.DownloadedBytes);
        Assert.Equal(transfer.DownloadedBytes, handler.Requests.Sum(r => r.To - r.From + 1));
        Assert.All(paths, name => Assert.Equal(volumes[^1].Name, name));
        AssertStaged(target, manifest, volumes[^1].Data);

        paths.Clear();
        handler.Requests.Clear();
        _ = await hub.TokenizerAsync(model, default);
        Assert.Equal(volumes[0].Name, Assert.Single(paths));
        Assert.Equal((0L, source.DataOffset - 1), Assert.Single(handler.Requests));

        paths.Clear();
        var crossing = await hub.ReadManifestAsync(model, follower with { Layers = new(1, 2) }, default);
        Assert.Equal(18 + extra, crossing.Weights.Length);
        Assert.Equal(2, crossing.Weights.Select(x => x.Slice.File).Distinct().Count());
        Assert.Equal(volumes.TakeLast(2).Select(v => v.Name), paths);
        var joined = await cache.FetchAsync(hub, crossing, Memory, default);
        Assert.Equal(crossing.Weights.Where(t => t.Slice.File == GgufSource.Name(count - 1))
            .Sum(t => t.Slice.Length), joined.ReusedBytes);

        var bad = source with { TensorVolumes = source.TensorVolumes.ToArray() };
        bad.TensorVolumes[0] = ushort.MaxValue;
        Assert.Throws<InvalidDataException>(() => (model with { Gguf = bad }).Validate());
        Assert.Throws<InvalidDataException>(() => (model with { Gguf = source with
            { Additional = [last with { Remote = "../wrong.gguf" }] } }).Validate());

        foreach (var volume in volumes)
            await File.WriteAllBytesAsync(Path.Combine(_directory, volume.Name), volume.Data);
        var local = await GgufArchive.OpenAsync(Path.Combine(_directory, volumes[^1].Name), 100_000, default);
        Assert.Equal(model.Config.Shape, local.Config.Shape);
        Assert.Equal(38 + extra, local.Tensors.Count);
        Assert.Equal(factors, RotaryWeights.Read(local.Config.Shape, local) != null);
        Assert.Equal(2, local.Tensors.DistinctBy(t => t.File).Count());
        await File.WriteAllBytesAsync(Path.Combine(_directory, volumes[^1].Name),
            GgufFile(architecture, volume: count - 1, metadataOnly: metadataOnly, declaredVolume: 0));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            GgufArchive.OpenAsync(Path.Combine(_directory, volumes[0].Name), 100_000, default));
    }
}
