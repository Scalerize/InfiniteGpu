using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Storage;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed partial class AdapterRangeTests
{
    private static readonly DecoderConfig Model = new()
    {
        ModelType = "llama", NumHiddenLayers = 32, HiddenSize = 64, IntermediateSize = 128,
        VocabSize = 128, MaxPositionEmbeddings = 512, NumAttentionHeads = 4, NumKeyValueHeads = 2
    };

    private static StageDefinition Stage(int start, int count) =>
        new(Model, new(128, 16, AdapterRank: 4), new(start, count));

    private sealed class Files : HttpMessageHandler
    {
        private readonly Dictionary<string, byte[]> _files = [];
        internal long Read { get; private set; }
        internal int Calls { get; private set; }
        internal string? Fault { get; init; }
        internal Action? OnRequest { get; init; }

        internal CheckpointPart Add(int first, int count, LayerRange selected, bool legacy) =>
            Add(Stage(first, count), selected, legacy);

        internal CheckpointPart Add(StageDefinition definition, LayerRange selected, bool legacy)
        {
            int first = definition.Layers.Start, count = definition.Layers.Count;
            var layout = new AdapterCheckpoint(definition);
            var file = Snapshot(definition);
            var url = $"https://checkpoints.invalid/{first}";
            _files.Add(url, file);
            var start = Math.Max(first, selected.Start);
            var end = Math.Min(first + count, selected.End);
            return new(url, Convert.ToHexString(SHA256.HashData(file)), first, count)
            {
                LayerHashes = legacy ? null : layout.LayerHashes(file).AsSpan(32 * (start - first), 32 * (end - start)).ToArray()
            };
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            OnRequest?.Invoke();
            ct.ThrowIfCancellationRequested();
            Assert.Equal(HttpMethod.Get, request.Method);
            var file = _files[request.RequestUri!.AbsoluteUri];
            Calls++;
            if (request.Headers.Range is not { Ranges: { Count: 1 } ranges } || Fault == "ignored")
            {
                Read += file.Length;
                if (Fault == "legacy") file[^1] ^= 1;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(file) });
            }
            var item = ranges.Single();
            long start = item.From!.Value, last = item.To!.Value;
            Assert.True(start >= 8 + BinaryPrimitives.ReadInt64LittleEndian(file) && last < file.LongLength);
            var bytes = file[(int)start..((int)last + 1)];
            Read += bytes.Length;
            if (Fault == "content") bytes[^1] ^= 1;
            var content = new ByteArrayContent(Fault == "truncated" ? bytes[..^1] : bytes);
            content.Headers.ContentRange = new ContentRangeHeaderValue(Fault == "start" ? start - 1 : start, last,
                Fault == "total" ? file.Length + 1 : file.Length);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = content });
        }
    }

    private static byte[] Snapshot(StageDefinition stage)
    {
        var layout = new AdapterCheckpoint(stage);
        var file = layout.Allocate(out int offset);
        int size = 0;
        var legacy = new SortedDictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var matrix in layout.Matrices)
        {
            int length = checked((int)matrix.Length);
            var random = new Random(matrix.Layer * 123 + matrix.Rows * 79 + matrix.Columns);
            random.NextBytes(file.AsSpan(offset + size, length));
            legacy[matrix.Name] = JsonSerializer.SerializeToElement(new
            {
                dtype = "F32", shape = new[] { matrix.Rows, matrix.Columns }, data_offsets = new[] { size, size + length }
            });
            size += length;
        }
        var encoded = JsonSerializer.SerializeToUtf8Bytes(legacy);
        Assert.True(file.AsSpan(8, encoded.Length).SequenceEqual(encoded));
        Assert.Equal(8 + ((encoded.Length + 7) & ~7) + size, file.Length);
        Assert.Equal(AdapterLayout.Elements(stage.Config.Shape, stage.Layers, stage.Workload.AdapterRank) * sizeof(float), size);
        return file;
    }

    [Theory]
    [InlineData(0, 32, false)]
    [InlineData(0, 1, false)]
    [InlineData(1, 21, false)]
    [InlineData(9, 18, false)]
    [InlineData(10, 4, true)]
    [InlineData(28, 4, true)]
    public async Task RecutMatchesTheStandaloneFileIncludingOrdinalNames(int start, int count, bool legacy)
    {
        var selected = Stage(start, count);
        using var handler = new Files();
        using var client = new HttpClient(handler);
        LayerRange[] ranges = [new(0, 11), new(11, 12), new(23, 9)];
        var needed = ranges.Where(r => r.End > start && r.Start < start + count).ToArray();
        var parts = needed.Select(r => handler.Add(r.Start, r.Count, selected.Layers, legacy)).ToArray();
        byte[] file = await AdapterArchive.DownloadAsync(selected, parts, client, url => new Uri(url), default);
        var baseline = Snapshot(selected);
        Assert.Equal(baseline, file);
        var all = ranges.Select(r => Snapshot(Stage(r.Start, r.Count))).ToArray();
        Assert.Equal(baseline, AdapterArchive.Select(selected, all));
        var layout = new AdapterCheckpoint(selected);
        Assert.Equal(legacy ? needed.Sum(r => new AdapterCheckpoint(Stage(r.Start, r.Count)).Length)
            : layout.Length - layout.HeaderLength, handler.Read);
        Assert.True(handler.Calls <= count);
    }

    [Theory]
    [InlineData("content")]
    [InlineData("truncated")]
    [InlineData("total")]
    [InlineData("start")]
    [InlineData("ignored")]
    [InlineData("legacy")]
    [InlineData("hash")]
    [InlineData("gap")]
    [InlineData("overlap")]
    public async Task RejectsInvalidSlices(string fault)
    {
        var selected = Stage(2, 4);
        using var handler = new Files { Fault = fault };
        using var client = new HttpClient(handler);
        var part = handler.Add(0, 12, selected.Layers, fault == "legacy");
        CheckpointPart[] sources = fault switch
        {
            "gap" => [],
            "overlap" => [part, part],
            "hash" => [part with { LayerHashes = new byte[1] }],
            _ => [part]
        };
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            AdapterArchive.DownloadAsync(selected, sources, client, url => new Uri(url), default));
    }

    private sealed class Pipe : MemoryStream
    {
        public override bool CanSeek => false;
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task PrivatePipeRestoresInFileOrderAndLeavesTheFollowingMessageIntact(bool firstOld, bool secondOld)
    {
        using var handler = new Files();
        using var client = new HttpClient(handler);
        var stage = Stage(1, 21);
        var layout = new AdapterCheckpoint(stage);
        var parts = new[]
        {
            handler.Add(0, 7, stage.Layers, firstOld), handler.Add(7, 18, stage.Layers, secondOld)
        };
        using var pipe = new Pipe();
        await AdapterArchive.DownloadToAsync(stage, parts, client, url => new Uri(url), pipe, default);
        var expected = Snapshot(stage);
        Assert.Equal(expected, pipe.ToArray());
        pipe.WriteByte(42);
        using var source = new MemoryStream(pipe.ToArray());
        using var sink = new Pipe();
        var digests = await layout.TransferAsync(source, sink, default);
        Assert.Equal(42, source.ReadByte());
        Assert.Equal(expected, sink.ToArray());
        Assert.Equal(Convert.ToHexString(SHA256.HashData(expected)), digests.Sha256);
        Assert.Equal(layout.LayerHashes(expected), digests.LayerHashes);
        expected[12] ^= 1;
        using var tampered = new MemoryStream(expected);
        await Assert.ThrowsAsync<InvalidDataException>(() => layout.TransferAsync(tampered, Stream.Null, default));
    }

    [Fact]
    public async Task FileSourcesRejectTamperingAndUseOnlyTheirOwnLayers()
    {
        string path = Path.GetTempFileName();
        try
        {
            var whole = Stage(0, 32);
            var expected = Snapshot(whole);
            string sha = Convert.ToHexString(SHA256.HashData(expected));
            await File.WriteAllBytesAsync(path, expected);
            await using (var file = await AdapterArchive.FilePart.OpenAsync(path, whole, sha, default))
            {
                foreach (var target in new[] { Stage(0, 10), Stage(10, 4), Stage(14, 18) })
                {
                    using var pipe = new Pipe();
                    await AdapterArchive.SelectToAsync(target, [file], pipe, default);
                    Assert.Equal(Snapshot(target), pipe.ToArray());
                }
            }
            expected[^1] ^= 1;
            await File.WriteAllBytesAsync(path, expected);
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                AdapterArchive.FilePart.OpenAsync(path, whole, sha, default));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task ACheckpointLargerThanAManagedArrayCanStartAndCancelWithoutLargeBuffers()
    {
        var stage = Stage(0, 32) with
        {
            Config = Model with { HiddenSize = 16384, IntermediateSize = 32768, NumAttentionHeads = 128, NumKeyValueHeads = 64 },
            Workload = new(256, 64, AdapterRank: 512)
        };
        var layout = new AdapterCheckpoint(stage);
        Assert.True(layout.Length > Array.MaxLength);
        using var prefix = new MemoryStream();
        layout.WriteHeader(prefix);
        prefix.Position = 0;
        await Assert.ThrowsAsync<EndOfStreamException>(() => layout.TransferAsync(prefix, Stream.Null, default));
        await Assert.ThrowsAsync<OperationCanceledException>(() => layout.TransferAsync(prefix, Stream.Null, new(true)));
    }

    [Fact]
    public void LargeLayoutCanBeMeasuredWithoutMaterializingIt()
    {
        var stage = Stage(0, 32) with
        {
            Config = Model with { HiddenSize = 8192, IntermediateSize = 32768, NumAttentionHeads = 64, NumKeyValueHeads = 32 },
            Workload = new(256, 64, AdapterRank: 384)
        };
        var layout = new AdapterCheckpoint(stage);
        Assert.True(layout.Length > 1L << 30 && layout.Length < Array.MaxLength);
    }
}
