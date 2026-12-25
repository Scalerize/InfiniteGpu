using System.Collections.Concurrent;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Storage;
using Xunit;

namespace InfiniteGPU.HubTests;

/// <summary>In-process HTTP messages only. The scratch cache is private to the test output.</summary>
public sealed partial class HubTransferTests : IDisposable
{
    private const long Memory = 1024L * 1024 * 1024;
    private readonly string _directory = Path.Combine(AppContext.BaseDirectory, $"hub-{Guid.NewGuid():N}");

    private sealed class Handler(Func<HttpRequestMessage, int, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        private int _calls;
        public readonly ConcurrentQueue<(long From, long To)> Requests = new();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Headers.Range?.Ranges.Single() is { } range)
                Requests.Enqueue((range.From!.Value, range.To!.Value));
            return send(request, Interlocked.Increment(ref _calls), ct);
        }
    }

    private static (HubManifest Manifest, byte[] Content) Fixture(int gap = 0, int layers = 1, bool tied = false)
    {
        var config = new DecoderConfig
        {
            ModelType = "qwen2", NumHiddenLayers = layers, Dtype = "bfloat16", HiddenSize = 24, IntermediateSize = 32,
            NumAttentionHeads = 3, NumKeyValueHeads = 1, MaxPositionEmbeddings = 128, VocabSize = 47,
            TieWordEmbeddings = tied
        };
        var revision = new HubRevision("offline/fixture", new string('a', 40), false, config);
        var stage = new StageDefinition(config, new Workload(64, 32), new LayerRange(0, layers));
        long offset = 4096;
        var weights = new List<WeightSlice>();
        foreach (var shape in WeightLayout.ForStage(config.Shape, stage.Layers, false))
        {
            weights.Add(new(shape.Name, "model.safetensors", offset, 2 * shape.Elements, "BF16", shape.Dimensions));
            offset += 2 * shape.Elements + gap;
        }
        byte[] source = new byte[offset];
        new Random(945).NextBytes(source);
        return (new(revision, stage, weights.Select(w => new HubWeight(w, offset)).ToArray()), source);
    }

    private static HttpResponseMessage Slice(HttpRequestMessage request, byte[] bytes, int? truncate = null)
    {
        var range = request.Headers.Range!.Ranges.Single();
        int from = checked((int)range.From!.Value);
        int length = checked((int)range.To!.Value - from + 1);
        var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
        {
            Content = new ByteArrayContent(bytes, from, truncate ?? length)
        };
        response.Content.Headers.ContentRange = new(from, range.To.Value, bytes.Length);
        response.Content.Headers.ContentLength = length;
        return response;
    }

    private static void AssertContents(TensorCache cache, HubManifest manifest, byte[] bytes)
    {
        foreach (var weight in manifest.Weights)
        {
            var slice = weight.Slice;
            var mapped = cache.Resolve(slice.Name);
            Assert.Equal(0, mapped.Offset);
            Assert.Equal(bytes.AsSpan((int)slice.Offset, (int)slice.Length).ToArray(), File.ReadAllBytes(mapped.File));
        }
    }

    [Fact]
    public async Task ResumesInsideTensorAfterRateLimitAndTwoInterruptedBodies()
    {
        var (manifest, bytes) = Fixture();
        var first = manifest.Weights[0].Slice;
        var progress = new List<long>();
        var clock = Stopwatch.StartNew();
        var handler = new Handler((req, n, _) =>
        {
            if (n == 1)
            {
                var rateLimit = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                rateLimit.Headers.RetryAfter = new(TimeSpan.FromSeconds(1));
                return Task.FromResult(rateLimit);
            }
            Assert.True(clock.ElapsedMilliseconds >= 975);
            return Task.FromResult(Slice(req, bytes, n switch { 2 => 123, 3 => (int)first.Length - 100, _ => null }));
        });
        using var hub = new HubClient(handler);
        using var cache = new TensorCache(_directory, Memory);
        var result = await cache.FetchAsync(hub, manifest, Memory, default, progress: progress.Add);
        long total = manifest.Weights.Sum(w => w.Slice.Length);
        Assert.Equal(new HubTransfer(total, total, manifest.Weights.Length, 4, 0), result);
        Assert.Equal([first.Offset, first.Offset, first.Offset + 123, first.Offset + first.Length + 23],
            handler.Requests.Select(r => r.From));
        Assert.All(handler.Requests, r => Assert.Equal(bytes.Length - 1, r.To));
        AssertContents(cache, manifest, bytes);
        Assert.Equal(0, progress[0]);
        Assert.Equal(total, progress[^1]);
        Assert.True(progress.Count is >= 3 and <= 6);
        Assert.Equal(progress.Distinct().Order(), progress);
    }

    [Fact]
    public async Task CancellationPreservesIndexedTensorsAndNextOpenSkipsThem()
    {
        var (manifest, bytes) = Fixture(gap: 1);
        var first = manifest.Weights[0].Slice;
        using var stop = new CancellationTokenSource();
        var handler = new Handler((req, n, _) =>
        {
            if (n == 2)
            {
                // This JSON has already been published, even before cancellation runs the finally block.
                var path = Assert.Single(Directory.GetFiles(_directory, "*.index"));
                var entries = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllBytes(path))!;
                Assert.Single(entries);
                Assert.True(File.Exists(Path.Combine(_directory, entries[first.Name] + ".tensor")));
                stop.Cancel();
                stop.Token.ThrowIfCancellationRequested();
            }
            return Task.FromResult(Slice(req, bytes));
        });
        using (var hub = new HubClient(handler))
        using (var initial = new TensorCache(_directory, Memory))
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                initial.FetchAsync(hub, manifest, Memory, stop.Token, connections: 1));
        Assert.Equal(2, handler.Requests.Count);
        string orphan = Path.Combine(_directory, $"{Guid.NewGuid():N}.incoming");
        string untouched = Path.Combine(_directory, "other.incoming");
        File.WriteAllBytes(orphan, [1]);
        File.WriteAllBytes(untouched, [2]);
        using var cache = new TensorCache(_directory, Memory);
        using var resumed = new HubClient(new Handler((req, _, _) =>
        {
            Assert.NotEqual(first.Offset, req.Headers.Range!.Ranges.Single().From);
            return Task.FromResult(Slice(req, bytes));
        }));
        var result = await cache.FetchAsync(resumed, manifest, Memory, default);
        Assert.Equal(first.Length, result.ReusedBytes);
        Assert.Equal(manifest.Weights.Length - 1, result.Requests);
        Assert.False(File.Exists(orphan));
        Assert.True(File.Exists(untouched));
        AssertContents(cache, manifest, bytes);
    }

    [Fact]
    public async Task VerifiedCacheReportsFullProgressAndCorruptionRedownloadsOnlyOneTensor()
    {
        var (manifest, bytes) = Fixture();
        var handler = new Handler((req, _, _) => Task.FromResult(Slice(req, bytes)));
        using var hub = new HubClient(handler);
        using var cache = new TensorCache(_directory, Memory);
        var initial = await cache.FetchAsync(hub, manifest, Memory, default);
        var progress = new List<long>();
        var hit = await cache.FetchAsync(hub, manifest, Memory, default, progress: progress.Add);
        Assert.Equal(0, hit.Requests);
        Assert.Equal(initial.AssignedBytes, hit.ReusedBytes);
        Assert.Equal(0, progress[0]);
        Assert.Equal(initial.AssignedBytes, progress[^1]);
        Assert.Equal(progress.Distinct().Order(), progress);

        var broken = manifest.Weights[3].Slice;
        File.WriteAllBytes(cache.Resolve(broken.Name).File, new byte[broken.Length]);
        var fixedUp = await cache.FetchAsync(hub, manifest, Memory, default);
        Assert.Equal(1, fixedUp.Requests);
        Assert.Equal(broken.Length, fixedUp.DownloadedBytes);
        Assert.Equal((broken.Offset, broken.Offset + broken.Length - 1), handler.Requests.Last());
        AssertContents(cache, manifest, bytes);
    }

    [Fact]
    public async Task ParallelRangesShareOneProgressCounterAndOneAtomicIndex()
    {
        var (manifest, bytes) = Fixture(gap: 1);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new Handler(async (req, n, ct) =>
        {
            if (n == 3) ready.SetResult();
            if (n <= 3)
            {
                await ready.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                await Task.Delay(TimeSpan.FromMilliseconds(1050), ct);
            }
            return Slice(req, bytes);
        });
        using var hub = new HubClient(handler);
        using var cache = new TensorCache(_directory, Memory);
        var progress = new List<(long Timestamp, long Value)>();
        var totals = await cache.FetchAsync(hub, manifest, Memory, default,
            progress: bytesSoFar => progress.Add((Environment.TickCount64, bytesSoFar)));
        Assert.Equal(manifest.Weights.Length, totals.Requests);
        Assert.Equal(0, progress[0].Value);
        Assert.Equal(totals.AssignedBytes, progress[^1].Value);
        Assert.True(progress.Count >= 3);
        for (int i = 1; i < progress.Count; i++)
        {
            Assert.True(progress[i].Value > progress[i - 1].Value);
            if (i < progress.Count - 1)
                Assert.True(progress[i].Timestamp - progress[i - 1].Timestamp >= 975);
        }
        var index = Assert.Single(Directory.GetFiles(_directory, "*.index"));
        var entries = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllBytes(index))!;
        Assert.Equal(manifest.Weights.Length, entries.Count);
        Assert.Empty(Directory.GetFiles(_directory, "*.partial"));
        AssertContents(cache, manifest, bytes);
    }

    [Fact]
    public async Task CheckpointAdvancesWhileAnotherTensorIsDownloading()
    {
        var (manifest, bytes) = Fixture(gap: 1);
        var handler = new Handler(async (req, n, ct) =>
        {
            if (n == 3) await Task.Delay(2100, ct);
            if (n == 4)
            {
                var index = Assert.Single(Directory.GetFiles(_directory, "*.index"));
                var entries = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllBytes(index))!;
                Assert.Contains(manifest.Weights[0].Slice.Name, entries.Keys);
                Assert.Contains(manifest.Weights[1].Slice.Name, entries.Keys);
                Assert.DoesNotContain(manifest.Weights[3].Slice.Name, entries.Keys);
            }
            return Slice(req, bytes);
        });
        using var hub = new HubClient(handler);
        using var cache = new TensorCache(_directory, Memory);
        await cache.FetchAsync(hub, manifest, Memory, default, connections: 1);
        AssertContents(cache, manifest, bytes);
    }

    [Fact]
    public async Task SafeTensorsHeaderResumesWithoutLosingItsDeclaredShardSize()
    {
        var (manifest, bytes) = Fixture();
        long offset = manifest.Weights[0].Slice.Offset;
        var header = JsonSerializer.SerializeToUtf8Bytes(manifest.Weights.ToDictionary(w => w.Slice.Name, w => new
        {
            dtype = w.Slice.DType, shape = w.Slice.Dimensions,
            data_offsets = new[] { w.Slice.Offset - offset, w.Slice.Offset + w.Slice.Length - offset }
        }));
        bytes.AsSpan(8, checked((int)offset - 8)).Fill((byte)' ');
        header.CopyTo(bytes, 8);
        BinaryPrimitives.WriteInt64LittleEndian(bytes, offset - 8);
        var handler = new Handler((req, n, _) => Task.FromResult(Slice(req, bytes, n == 2 ? 11 : null)));
        using var hub = new HubClient(handler);
        var layout = await hub.ReadManifestAsync(manifest.Revision, manifest.Stage, default);
        Assert.Equal([0L, 8L, 19L], handler.Requests.Select(r => r.From));
        Assert.Equal(manifest.Weights.Select(x => x.Slice.Name), layout.Weights.Select(x => x.Slice.Name));
        using var cache = new TensorCache(_directory, Memory);
        await cache.FetchAsync(hub, layout, Memory, default);
        AssertContents(cache, manifest, bytes);
    }

    [Fact]
    public async Task ChangedShardLengthOnResumeRefusesToCommit()
    {
        var (manifest, bytes) = Fixture();
        var handler = new Handler((req, n, _) =>
            Task.FromResult(n == 1 ? Slice(req, bytes, 2) : Slice(req, [.. bytes, 0])));
        using var hub = new HubClient(handler);
        using var cache = new TensorCache(_directory, Memory);
        await Assert.ThrowsAsync<InvalidDataException>(() => cache.FetchAsync(hub, manifest, Memory, default));
        Assert.Equal(2, handler.Requests.Count);
        Assert.Empty(cache.Inventory(100));
        Assert.Empty(Directory.GetFiles(_directory, "*.incoming"));
    }

    [Fact]
    public async Task ResumeUses64BitOffsetsAndNeverBuffersAGigabyteRange()
    {
        const long start = 5_500_000_000, end = start + 1_550_000_000;
        var handler = new Handler((req, _, _) =>
        {
            var range = req.Headers.Range!.Ranges.Single();
            var response = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent([1, 2, 3]) };
            response.Content.Headers.ContentRange = new(range.From!.Value, end, end + 1);
            response.Content.Headers.ContentLength = end - range.From.Value + 1;
            return Task.FromResult(response);
        });
        using var hub = new HubClient(handler);
        using var range = new HubClient.RangeReader(hub, new("https://huggingface.co/offline"),
            start, end, end + 1, default);
        Assert.Equal(3, await range.ReadAsync(new byte[64]));
        Assert.Equal(3, await range.ReadAsync(new byte[64]));
        Assert.Equal([(start, end), (start + 3, end)], handler.Requests.ToArray());
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.PartialContent)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task PermanentErrorsOrExcessiveBackoffNeverRetry(HttpStatusCode status)
    {
        var (manifest, _) = Fixture();
        var handler = new Handler((_, _, _) =>
        {
            var response = new HttpResponseMessage(status);
            response.Headers.RetryAfter = new(TimeSpan.FromMinutes(5));
            return Task.FromResult(response);
        });
        using var hub = new HubClient(handler);
        using var cache = new TensorCache(_directory, Memory);
        var error = await Assert.ThrowsAnyAsync<HttpRequestException>(() =>
            cache.FetchAsync(hub, manifest, Memory, default));
        Assert.Equal(status, error.StatusCode);
        Assert.Single(handler.Requests);
        Assert.Empty(cache.Inventory(100));
        Assert.Empty(Directory.GetFiles(_directory, "*.incoming"));
    }

    [Fact]
    public async Task TimeoutsAndBadGatewaysExhaustOneBoundedBudget()
    {
        var (manifest, _) = Fixture();
        var handler = new Handler((_, n, _) => n switch
        {
            1 => throw new TaskCanceledException("Synthetic header timeout."),
            2 => throw new IOException("Synthetic connection reset."),
            _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.GatewayTimeout))
        });
        using var hub = new HubClient(handler);
        using var cache = new TensorCache(_directory, Memory);
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => cache.FetchAsync(hub, manifest, Memory, default));
        Assert.Equal(5, handler.Requests.Count);
        Assert.Empty(cache.Inventory(100));
    }

    [Fact]
    public async Task InventoryPersistsMultipleRevisionsMergesAndSplitsOnEviction()
    {
        var (all, bytes) = Fixture(layers: 5);
        var other = all with { Revision = all.Revision with { Repository = "offline/other", Commit = new string('b', 40) } };
        var handler = new Handler((req, _, _) => Task.FromResult(Slice(req, bytes)));
        using var hub = new HubClient(handler);
        async Task<HubTransfer> Fetch(HubManifest model, int start, int count)
        {
            var stage = model.Stage with { Layers = new(start, count) };
            var names = WeightLayout.ForStage(stage.Config.Shape, stage.Layers, false).Select(s => s.Name).ToHashSet();
            var parts = model.Weights.Where(w => names.Contains(w.Slice.Name)).ToArray();
            using var cache = new TensorCache(_directory, Memory);
            return await cache.FetchAsync(hub, model with { Stage = stage, Weights = parts }, Memory, default,
                recordProvider: true);
        }
        await Fetch(all, 1, 2);
        Assert.Equal(new LayerRange(1, 2), Assert.Single(TensorCache.ProviderInventory(_directory)).Layers);
        await Fetch(other, 3, 2);
        await Fetch(all, 0, 1);
        await Fetch(all, 3, 2);
        var hints = TensorCache.ProviderInventory(_directory);
        Assert.Equal(2, hints.Count);
        Assert.Equal(new LayerRange(3, 2), hints.Single(h => h.Repository == other.Revision.Repository).Layers);
        var first = hints.Single(h => h.Repository == all.Revision.Repository);
        Assert.Equal(new LayerRange(0, 5), first.Layers);
        Assert.Equal(all.Weights.Sum(w => w.Slice.Length), first.StoredBytes);
        Assert.Equal(0, (await Fetch(all, 0, 5)).DownloadedBytes);

        var evicted = all.Weights.Single(w => w.Slice.Name == "model.layers.2.self_attn.k_proj.weight").Slice;
        var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            bytes.AsSpan((int)evicted.Offset, (int)evicted.Length)));
        string path = Path.Combine(_directory, digest + ".tensor");
        File.Delete(path);
        var after = TensorCache.ProviderInventory(_directory).Single(h => h.Repository == all.Revision.Repository);
        Assert.True(after.Layers.End <= 2 || after.Layers.Start > 2);
        Assert.Equal(2, after.Layers.Count);
        Assert.Equal(evicted.Length, (await Fetch(all, 0, 5)).DownloadedBytes);
        await File.WriteAllBytesAsync(path, new byte[evicted.Length]);
        // A same-size damaged file is only a scheduling hint. FetchAsync checks contents before use.
        Assert.Equal(5, TensorCache.ProviderInventory(_directory).Single(h => h.Repository == all.Revision.Repository).Layers.Count);
        Assert.Equal(evicted.Length, (await Fetch(all, 0, 5)).DownloadedBytes);
        File.WriteAllText(path, "short");
        Assert.Equal(2, TensorCache.ProviderInventory(_directory).Single(h => h.Repository == all.Revision.Repository).Layers.Count);
        Assert.Single(TensorCache.ProviderInventory(_directory, 1));
        foreach (var index in Directory.EnumerateFiles(_directory, "*.index"))
            await File.WriteAllTextAsync(index, "{");
        Assert.Empty(TensorCache.ProviderInventory(_directory));
    }

    [Fact]
    public async Task PrivateFetchNeverCreatesProviderAdvertisement()
    {
        var (manifest, bytes) = Fixture();
        var handler = new Handler((req, _, _) => Task.FromResult(Slice(req, bytes)));
        using var hub = new HubClient(handler);
        using var cache = new TensorCache(_directory, Memory);
        await cache.FetchAsync(hub, manifest, Memory, default);
        Assert.Empty(TensorCache.ProviderInventory(_directory));
        Assert.Empty(Directory.GetFiles(_directory, "*.provider"));
    }

    public void Dispose()
    {
        if (!Directory.Exists(_directory)) return;
        foreach (var child in Directory.EnumerateDirectories(_directory))
        {
            foreach (string file in Directory.EnumerateFiles(child)) File.Delete(file);
            Directory.Delete(child);
        }
        foreach (string file in Directory.EnumerateFiles(_directory)) File.Delete(file);
        Directory.Delete(_directory);
    }
}
