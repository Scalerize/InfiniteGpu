using System.Buffers.Binary;
using System.Net;
using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Storage;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed partial class HubTransferTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ShardInspectionOverlapsFourHeadersWithinTheSingleBufferBudget(bool cancel, bool overflow)
    {
        const int shards = 8, budget = 8192;
        var fixture = RankFixture.Create(24, false, false);
        var model = fixture.Model with { Sharded = true, ReadPolicy = new(budget, overflow ? 10000 : 32768) };
        var map = new Dictionary<string, string>();
        var files = new Dictionary<string, byte[]>();
        for (int i = 0; i < shards; ++i)
        {
            string name = $"model-{i + 1:D5}-of-{shards:D5}.safetensors";
            var weights = fixture.Weights.Where((_, j) => j % shards == i).ToArray();
            foreach (var item in weights) map.Add(item.Name, name);
            byte[] header = HubClient.CompactHeader(weights);
            int size = i == 0 ? budget : header.Length - 8;
            Assert.True(size <= budget / 4 || i == 0);
            var file = new byte[8 + size + weights.Sum(t => t.Length)];
            file.AsSpan(8, size).Fill((byte)' ');
            header.CopyTo(file, 0);
            BinaryPrimitives.WriteInt64LittleEndian(file, size);
            files.Add(name, file);
        }
        var index = JsonSerializer.SerializeToUtf8Bytes(new { weight_map = map });
        Assert.True(index.Length < model.ReadPolicy.MaxMetadataBytes);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var four = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int active = 0, bytes = 0, leading = 0, calls = 0;
        var handler = new Handler(async (request, _, token) =>
        {
            Interlocked.Increment(ref calls);
            string path = Path.GetFileName(request.RequestUri!.AbsolutePath);
            if (path == "model.safetensors.index.json")
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(index) };
            var range = request.Headers.Range!.Ranges.Single();
            int count = checked((int)(range.To!.Value - range.From!.Value + 1));
            int current = Interlocked.Increment(ref active);
            int allocated = Interlocked.Add(ref bytes, count);
            try
            {
                Assert.InRange(current, 1, 4);
                Assert.InRange(allocated, 1, budget);
                if (range.From == 0)
                {
                    Assert.Equal(8, count);
                    Interlocked.Increment(ref leading);
                    if (current == 4) four.TrySetResult();
                    await four.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
                    if (cancel)
                    {
                        stop.Cancel();
                        token.ThrowIfCancellationRequested();
                    }
                }
                else
                {
                    Assert.Equal(8, range.From);
                    Assert.Equal(BinaryPrimitives.ReadInt64LittleEndian(files[path]), count);
                    if (count == budget)
                    {
                        Assert.Equal(shards, Volatile.Read(ref leading));
                        Assert.Equal(1, current);
                    }
                    await Task.Yield();
                }
                return Slice(request, files[path]);
            }
            finally
            {
                Interlocked.Decrement(ref active);
                Interlocked.Add(ref bytes, -count);
            }
        });
        using var hub = new HubClient(handler);
        using var cache = new TensorCache(_directory, Memory);
        var rank = fixture.Rank(1);
        var full = rank with { Layers = new(0, model.Config.NumHiddenLayers) };
        var read = cache.ManifestAsync(hub, model, full, stop.Token);
        if (cancel) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
        else if (overflow) await Assert.ThrowsAsync<InvalidDataException>(() => read);
        else
        {
            var manifest = await read;
            Assert.Equal(1 + 2 * shards, calls);
            Assert.Equal(fixture.Weights.Length, manifest.Weights.Length);
            var projected = await cache.ManifestAsync(hub, model, rank, stop.Token);
            Assert.Equal(fixture.Expected(rank.Layers.Slice!).Count, projected.Weights.Length);
            Assert.Equal(1 + 2 * shards, calls);
        }
        Assert.True(four.Task.IsCompletedSuccessfully);
        Assert.Equal(0, active);
        Assert.Equal(0, bytes);
        if (cancel || overflow) Assert.Empty(Directory.GetFiles(_directory, "*.layout"));
    }
}
