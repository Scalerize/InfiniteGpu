using System.Buffers.Binary;
using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using Xunit;

namespace InfiniteGPU.PartitionTests;

public sealed class AdapterLayoutTests
{
    private const string Base = "test/basis";
    private const string Adapter = "test/factors";
    private const string Revision = RepositoryFixture.Revision;
    private const int Limit = 1 << 20;
    private static readonly LowRankLayout Layout = new("data/tuning.safetensors", "block.", "alphaOverRank");

    [Fact]
    public async Task ReadScalarsOnlyAndPinSelectedFolder()
    {
        var root = Directory.CreateTempSubdirectory("InfiniteGPU-Adapter-");
        try
        {
            var folder = root.CreateSubdirectory("encoder");
            await File.WriteAllTextAsync(Path.Combine(folder.FullName, "config.json"), """{"model_type":"unseen"}""");
            var file = HubClient.CompactHeader([Slice("W", "F32", 256, [8, 8])]);
            await File.WriteAllBytesAsync(Path.Combine(folder.FullName, "model.safetensors"), [.. file, .. new byte[256]]);
            string remote = root.CreateSubdirectory("data").FullName;
            string tail = Path.Combine(remote, "tuning.safetensors");
            var scalars = HubClient.CompactHeader([
                Slice("block.a.alpha", "F16", 2, []), Slice("block.b.alpha", "BF16", 2, [1]),
                Slice("block.a.lora_A.weight", "F32", 128, [4, 8]),
                Slice("block.c.alpha", "F32", 4, []), Slice("block.d.alpha", "F64", 8, [1]),
                Slice("block.a.lora_B.weight", "F32", 128, [8, 4])
            ]);
            byte[] data = new byte[272];
            BinaryPrimitives.WriteHalfLittleEndian(data, (Half)4);
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(2), (ushort)(BitConverter.SingleToUInt32Bits(8) >> 16));
            BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(132), 16);
            BinaryPrimitives.WriteDoubleLittleEndian(data.AsSpan(136), 32);
            await File.WriteAllBytesAsync(tail, [.. scalars, .. data]);
            var tracker = new Trace(new RepositoryFixture(
                new RepositoryFixture.Snapshot(Base, Revision, root.FullName),
                new RepositoryFixture.Snapshot(Adapter, Revision, root.FullName)));
            using var hub = new HubClient(tracker);
            Task<CheckpointSnapshot> Read(LowRankLayout layout) =>
                hub.SnapshotWithAdapterAsync(Adapter, Revision, $"{Base}/encoder@{Revision}", 0.75, Limit, default,
                    layout: layout);

            var basis = await Read(Layout);
            Assert.Equal("encoder/", basis.Location.Folder);
            var adapter = Assert.Single(basis.Adapters);
            Assert.Equal($"{Adapter}@{Revision}/data/tuning.safetensors", adapter.PinnedFile);
            using var config = JsonDocument.Parse(adapter.Configuration);
            var values = config.RootElement.GetProperty("scalars").EnumerateObject().Select(s => s.Value.GetDouble());
            Assert.Equal(new double[] { 4, 8, 16, 32 }, values);
            long start = scalars.Length;
            Assert.Equal(new[] { (0L, 7L), (8L, start - 1), (start, start + 3), (start + 132, start + 143) }, tracker.Reads);

            await Assert.ThrowsAsync<InvalidDataException>(() => Read(Layout with { Scaling = "baked" }));
            await Assert.ThrowsAsync<InvalidDataException>(() => Read(Layout with { Prefix = "../" }));
            await Assert.ThrowsAsync<InvalidDataException>(() => Read(Layout with { File = "../a.safetensors" }));
            await Assert.ThrowsAsync<InvalidDataException>(() => Read(Layout with { Alpha = double.NaN }));
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                Read(Layout with { Projections = [new("W", ["K"], [2, 2], [0, 0])] }));
            BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(132), float.NaN);
            await File.WriteAllBytesAsync(tail, [.. scalars, .. data]);
            await Assert.ThrowsAsync<InvalidDataException>(() => Read(Layout));
        }
        finally { root.Delete(true); }
    }

    private static WeightSlice Slice(string name, string type, int size, long[] dimensions) =>
        new(name, "", 0, size, type, dimensions);

    private sealed class Trace(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        internal readonly List<(long, long)> Reads = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith(Layout.File, StringComparison.Ordinal))
            {
                var range = Assert.Single(request.Headers.Range!.Ranges);
                Reads.Add((range.From!.Value, range.To!.Value));
            }
            return base.SendAsync(request, ct);
        }
    }
}
