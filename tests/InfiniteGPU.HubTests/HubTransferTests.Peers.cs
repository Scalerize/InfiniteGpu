using System.Security.Cryptography;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Storage;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed partial class HubTransferTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PeerUsesOnePrivateArchiveAndRequestsDistinctMissingRanges(bool cacheFits)
    {
        var (manifest, content) = Fixture(layers: 4);
        var repeated = manifest.Weights.Select(x => x.Slice).GroupBy(x => x.Length).MaxBy(g => g.Count())!;
        foreach (var slice in repeated)
            Array.Clear(content, (int)slice.Offset, (int)slice.Length);
        var sender = new PeerData(manifest, content);
        long total = manifest.Weights.Sum(t => t.Slice.Length);
        Assert.True(sender.Manifest.DistinctBytes < total);
        using var cache = new TensorCache(_directory, cacheFits ? 2 * total : total);
        for (int pass = 0; pass < 3; pass++)
        {
            var target = Directory.CreateDirectory(Path.Combine(_directory, $"stage-{pass}")).FullName;
            await cache.StagePeerAsync(sender.Manifest, target, Memory, sender.Request, sender.Read, default);
            AssertStaged(target, manifest, content);
            Assert.True(sender.Complete);
            Assert.Empty(Directory.GetFiles(_directory, "*.incoming"));
            if (pass == 0 || !cacheFits) Assert.Equal(sender.Manifest.DistinctBytes, sender.Sent);
            else if (pass == 1) Assert.Equal(0, sender.Sent);
            else Assert.Equal(repeated.Key, sender.Sent);
            if (cacheFits && pass == 1)
            {
                string key = sender.Manifest.Weights.First(w => w.Bytes == repeated.Key).Sha256;
                var file = Path.Combine(_directory, key + ".tensor");
                using var corrupt = File.OpenWrite(file);
                corrupt.WriteByte(1);
            }
            if (!cacheFits) Assert.Empty(cache.Inventory(int.MaxValue));
        }
    }

    [Theory]
    [InlineData("short")]
    [InlineData("corrupt")]
    [InlineData("cancel")]
    [InlineData("disk")]
    public async Task PeerDoesNotExposeIncompleteOrCorruptArchives(string failure)
    {
        var (manifest, content) = Fixture();
        var sender = new PeerData(manifest, content);
        using var cache = new TensorCache(_directory, failure == "disk" ? sender.Manifest.DistinctBytes - 1 : Memory);
        string target = Directory.CreateDirectory(Path.Combine(_directory, "stage")).FullName;
        using var stop = new CancellationTokenSource();
        async ValueTask<byte[]> Read(int remaining, CancellationToken ct)
        {
            byte[] data = await sender.Read(remaining, ct);
            if (failure == "cancel") stop.Cancel();
            if (failure == "corrupt") data[0] ^= 1;
            return failure == "short" ? [] : data;
        }
        Task Run() => cache.StagePeerAsync(sender.Manifest, target, Memory, sender.Request, Read, stop.Token);
        if (failure == "cancel") await Assert.ThrowsAnyAsync<OperationCanceledException>(Run);
        else if (failure == "disk") await Assert.ThrowsAsync<IOException>(Run);
        else await Assert.ThrowsAsync<InvalidDataException>(Run);
        Assert.Empty(Directory.GetFiles(target));
        Assert.Empty(Directory.GetFiles(_directory, "*.incoming"));
        Assert.Empty(cache.Inventory(100));
    }

    private sealed class PeerData
    {
        private readonly Dictionary<string, byte[]> _values = new(StringComparer.Ordinal);
        private readonly Queue<byte[]> _pending = [];
        private int _offset;
        internal WeightManifest Manifest { get; }
        internal long Sent { get; private set; }
        internal bool Complete => _pending.Count == 0 && _offset == 0;

        internal PeerData(HubManifest model, byte[] content)
        {
            Manifest = new(model.Stage, Array.ConvertAll(model.Weights, item =>
            {
                var t = item.Slice;
                var data = content.AsSpan((int)t.Offset, (int)t.Length).ToArray();
                string key = Convert.ToHexString(SHA256.HashData(data));
                _values.TryAdd(key, data);
                return new WeightDescriptor(t.Name, t.DType, t.Dimensions, t.Length, key);
            }));
        }

        internal Task Request(string[] hashes, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Assert.True(Complete);
            Assert.Equal(hashes.Length, hashes.Distinct().Count());
            Sent = 0;
            foreach (string key in hashes) _pending.Enqueue(_values[key]);
            return Task.CompletedTask;
        }

        internal ValueTask<byte[]> Read(int remaining, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var data = _pending.Peek();
            Assert.Equal(data.Length - _offset, remaining);
            int length = Math.Min(remaining, 107);
            byte[] block = data.AsSpan(_offset, length).ToArray();
            _offset += length;
            Sent += length;
            if (_offset == data.Length)
            {
                _offset = 0;
                _pending.Dequeue();
            }
            return ValueTask.FromResult(block);
        }
    }
}
