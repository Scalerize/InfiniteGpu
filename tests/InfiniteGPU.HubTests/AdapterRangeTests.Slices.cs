using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Storage;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed partial class AdapterRangeTests
{
    private static StageDefinition Slice(StageDefinition source, TensorSlice slice) => source with
    {
        Layers = source.Layers with { Slice = slice },
        Workload = source.Workload with { InferenceOnly = true }
    };

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task AttentionFactorsRepackInOrdinalOrderAcrossMixedCheckpointVersions(bool oldA, bool oldB)
    {
        var full = Stage(1, 21);
        // Two adjacent query ranks share a single key/value head.
        var local = Slice(full, new(3, 4, 3, 1, 1, 1, 96, 32));
        using var handler = new Files();
        using var client = new HttpClient(handler);
        var sources = new[] { handler.Add(0, 7, full.Layers, oldA), handler.Add(7, 18, full.Layers, oldB) };
        var expected = Reference(full, local, (m, r, c) =>
            m.Name.EndsWith("lora_A.weight", StringComparison.Ordinal) ? (r, c) :
            (r + (m.Name.Contains(".q_proj.", StringComparison.Ordinal) ? 48 : 16), c));
        using var pipe = new Pipe();
        await AdapterArchive.DownloadToAsync(local, sources, client, url => new Uri(url), pipe, default);
        Assert.Equal(expected, pipe.ToArray());
        long Count(int first, int size, bool legacy)
        {
            var layout = new AdapterCheckpoint(Stage(first, size));
            int layers = Math.Min(first + size, full.Layers.End) - Math.Max(first, full.Layers.Start);
            return legacy ? layout.Length : layers * (layout.Length - layout.HeaderLength) / size;
        }
        Assert.Equal(Count(0, 7, oldA) + Count(7, 18, oldB), handler.Read);
        Assert.Equal(expected, AdapterArchive.Select(local, [Snapshot(Stage(0, 7)), Snapshot(Stage(7, 18))]));
        Assert.Equal(expected, await AdapterArchive.DownloadAsync(local, sources, client, url => new Uri(url), default));
    }

    [Theory]
    [InlineData("mamba", false)]
    [InlineData("mamba", true)]
    [InlineData("hybrid", false)]
    [InlineData("joint", false)]
    [InlineData("separate", true)]
    [InlineData("grouped", false)]
    [InlineData("tiled", false)]
    public async Task MixerFactorsSelectInputBandsAndOutputColumns(string format, bool legacy)
    {
        int[] bands;
        DecoderConfig config;
        if (format == "mamba")
        {
            config = Model with
            {
                ModelType = SelectiveStateGeometry.Implementation, NumHiddenLayers = 1, HiddenSize = 512,
                IntermediateSize = 768, NumAttentionHeads = 0, NumKeyValueHeads = 0, HeadDim = 0,
                StateSpace = new("backbone.", 16, 8, 4, false, false, true)
            };
            bands = [768, 768];
        }
        else if (format == "hybrid")
        {
            var geometry = new HybridGeometry(64, 128, 4, 2, 16, 128, "c", 3, 5, 1e-5, 10000, 1000,
                .5, 1, false, false, true, false, 1);
            int count = 3 + WeightLayout.HybridBlock(geometry, "model.layers.0.", 0).Count();
            config = Model with
            {
                ModelType = HybridTextGeometry.Implementation, NumHiddenLayers = 1, HeadDim = 16,
                Hybrid = new(geometry, "model.", "lm_head.weight", 128, new string('A', count))
            };
            bands = [64, 64, 64];
        }
        else
        {
            bool joint = format != "separate";
            config = Model with
            {
                ModelType = "qwen3", NumHiddenLayers = 1, HiddenSize = 32, IntermediateSize = 64,
                Delta = new("r", 2, 6, 8, 4, 8, joint)
                    { RawParameters = format != "tiled", GroupedProjections = format == "grouped" }
            };
            int count = WeightLayout.ForStage(config.Shape, new(0, 1), false).Count();
            config = config with { Storage = new(Enumerable.Repeat((byte)GgmlType.F32, count).ToArray(), false, false) };
            bands = format == "grouped" ? [128] : joint ? [16, 16, 48, 48] : [16, 16, 48];
        }
        var full = new StageDefinition(config, new(128, 16, AdapterRank: 37), new(0, 1));
        int first = config.IntermediateSize / 2;
        var local = Slice(full, new(1, 2, config.NumAttentionHeads / 2, config.NumAttentionHeads / 2,
            config.Shape.KeyValueHeads / 2, config.Shape.KeyValueHeads / 2, first, first));
        var expected = Reference(full, local, (m, r, c) =>
        {
            if (m.Name.EndsWith("out_proj.lora_A.weight", StringComparison.Ordinal)) return (r, c + m.Columns);
            if (!m.Name.EndsWith("lora_B.weight", StringComparison.Ordinal) ||
                m.Name.EndsWith("out_proj.lora_B.weight", StringComparison.Ordinal)) return (r, c);
            int offset = 0;
            foreach (int band in bands)
            {
                if (r < band / 2) return (offset + band / 2 + r, c);
                r -= band / 2;
                offset += band;
            }
            throw new InvalidDataException();
        });
        using var handler = new Files();
        using var client = new HttpClient(handler);
        var source = handler.Add(full, full.Layers, legacy);
        using var pipe = new Pipe();
        await AdapterArchive.DownloadToAsync(local, [source], client, url => new Uri(url), pipe, default);
        Assert.Equal(expected, pipe.ToArray());
        byte[] all = Snapshot(full);
        Assert.Equal(expected, AdapterArchive.Select(local, [all]));
        string path = Path.GetTempFileName();
        try
        {
            await File.WriteAllBytesAsync(path, all);
            await using var file = await AdapterArchive.FilePart.OpenAsync(path, full, Convert.ToHexString(SHA256.HashData(all)), default);
            using var restored = new Pipe();
            await AdapterArchive.SelectToAsync(local, [file], restored, default);
            Assert.Equal(expected, restored.ToArray());
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DiscardedRowsRemainAuthenticatedBeforeThePipeCompletes(bool legacy)
    {
        // The rejected suffix of V alone occupies more than two transfer buffers.
        var full = Stage(0, 1) with
        {
            Config = Model with { HiddenSize = 1024, NumHiddenLayers = 1 },
            Workload = new(128, 16, AdapterRank: 129)
        };
        var local = Slice(full, new(0, 2, 0, 2, 0, 1, 0, 64));
        using var handler = new Files { Fault = legacy ? "legacy" : "content" };
        using var client = new HttpClient(handler);
        var source = handler.Add(full, local.Layers, legacy);
        using var pipe = new Pipe();
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            AdapterArchive.DownloadToAsync(local, [source], client, url => new Uri(url), pipe, default));
        Assert.Equal(legacy ? 0 : new AdapterCheckpoint(local).Length - 1, pipe.Length);
        using var valid = new Files();
        using var http = new HttpClient(valid);
        using var restored = new Pipe();
        await AdapterArchive.DownloadToAsync(local, [valid.Add(full, local.Layers, legacy)], http,
            url => new Uri(url), restored, default);
        Assert.Equal(AdapterArchive.Select(local, [Snapshot(full)]), restored.ToArray());
    }

    [Fact]
    public async Task FeedForwardRanksAcceptOnlyACanonicalEmptyCheckpointAndNoSignedLink()
    {
        var local = Slice(Stage(0, 32), new(1, 2, 4, 0, 2, 0, 64, 64));
        var target = new AdapterCheckpoint(local);
        Assert.True(target.Matrices.IsEmpty);
        Assert.Equal(16, target.Length);
        using var handler = new Files();
        using var client = new HttpClient(handler);
        using var pipe = new Pipe();
        await AdapterArchive.DownloadToAsync(local, [], client, _ => throw new InvalidOperationException(), pipe, default);
        Assert.Equal(target.Allocate(out _), pipe.ToArray());
        Assert.Equal(pipe.ToArray(), AdapterArchive.Select(local, []));
        var signed = handler.Add(0, 32, local.Layers, false);
        await Assert.ThrowsAsync<InvalidDataException>(() => AdapterArchive.DownloadToAsync(local, [signed], client,
            _ => throw new InvalidOperationException(), pipe, default));
        await Assert.ThrowsAsync<InvalidDataException>(() => AdapterArchive.DownloadToAsync(Stage(0, 32), [], client,
            _ => throw new InvalidOperationException(), pipe, default));
        Assert.Throws<InvalidDataException>(() => new AdapterCheckpoint(local with { Workload = Stage(0, 32).Workload }));
        Assert.Equal(0, handler.Calls);
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(true, "legacy")]
    [InlineData(true, "cancel")]
    public async Task OnlyLegacyFactorsUseTheReservedPrivateDirectoryAndAlwaysCleanUp(bool legacy, string? fault)
    {
        var full = Stage(0, 32);
        var local = Slice(full, new(1, 2, 2, 2, 1, 1, 64, 64));
        local = local with { Workload = local.Workload with { SpoolAdapter = legacy } };
        var directory = Directory.CreateTempSubdirectory("InfiniteGpu-Adapter-");
        try
        {
            using var cancel = new CancellationTokenSource();
            using var handler = new Files
            {
                Fault = fault,
                OnRequest = () =>
                {
                    if (legacy) Assert.Single(directory.GetFiles());
                    else Assert.Empty(directory.GetFiles());
                    if (fault == "cancel") cancel.Cancel();
                }
            };
            using var client = new HttpClient(handler);
            var source = handler.Add(full, local.Layers, legacy);
            using var pipe = new Pipe();
            Task Restore() => AdapterArchive.DownloadToAsync(local, [source], client, url => new Uri(url), pipe,
                directory.FullName, cancel.Token);
            if (fault == "cancel") await Assert.ThrowsAnyAsync<OperationCanceledException>(Restore);
            else if (fault != null) await Assert.ThrowsAsync<InvalidDataException>(Restore);
            else await Restore();
            Assert.Empty(directory.GetFiles());
            Assert.Equal(fault == null ? new AdapterCheckpoint(local).Length : 0, pipe.Length);
        }
        finally { directory.Delete(); }
    }

    [Fact]
    public async Task HugeRestoredAdapterCanCancelDuringTheFirstFactorWithoutMaterializingEitherCheckpoint()
    {
        var stage = Stage(0, 32) with
        {
            Config = Model with { HiddenSize = 16384, IntermediateSize = 32768, NumAttentionHeads = 128, NumKeyValueHeads = 64 },
            Workload = new(256, 64, AdapterRank: 512)
        };
        var local = Slice(stage, new(1, 2, 64, 64, 32, 32, 16384, 16384));
        var original = new AdapterCheckpoint(stage);
        var target = new AdapterCheckpoint(local);
        Assert.True(original.Length > target.Length && target.Length > Array.MaxLength);
        using var cancel = new CancellationTokenSource();
        using var output = new CancelAfterPrefix(cancel);
        using var handler = new FirstPage(original.Length);
        using var client = new HttpClient(handler);
        var source = new CheckpointPart("https://checkpoints.invalid/model", new string('a', 64), 0, 32)
            { LayerHashes = new byte[32 * SHA256.HashSizeInBytes] };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => AdapterArchive.DownloadToAsync(local, [source],
            client, url => new Uri(url), output, cancel.Token));
        Assert.Equal(target.HeaderLength + 65536, output.Length);
    }

    private sealed class FirstPage(long length) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var range = Assert.Single(request.Headers.Range!.Ranges);
            Assert.Equal(length - 1, range.To);
            var stream = new StreamContent(new MemoryStream(new byte[65536]));
            stream.Headers.ContentRange = new ContentRangeHeaderValue(range.From!.Value, range.To!.Value, length);
            stream.Headers.ContentLength = length - range.From;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = stream });
        }
    }

    private sealed class CancelAfterPrefix(CancellationTokenSource cancel) : MemoryStream
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken token = default)
        {
            var task = base.WriteAsync(bytes, token);
            if (bytes.Length == 65536) cancel.Cancel();
            return task;
        }
    }

    private static byte[] Reference(StageDefinition full, StageDefinition local,
        Func<AdapterCheckpoint.Matrix, int, int, (int Row, int Column)> source)
    {
        var layout = new AdapterCheckpoint(full);
        var input = Snapshot(full);
        int start = layout.HeaderLength;
        var expected = new AdapterCheckpoint(local);
        var output = expected.Allocate(out int position);
        Assert.Equal(AdapterLayout.Elements(local.Layers.Slice!.Local(local.Config.Shape), local.Layers,
            local.Workload.AdapterRank) * sizeof(float), output.Length - position);
        for (int i = 0; i < layout.Matrices.Length; ++i)
        {
            var original = layout.Matrices[i];
            var matrix = expected.Matrices[i];
            Assert.Equal(original.Name, matrix.Name);
            for (int row = 0; row < matrix.Rows; row++)
            for (int column = 0; column < matrix.Columns; column++)
            {
                var (r, c) = source(matrix, row, column);
                input.AsSpan(start + (r * original.Columns + c) * sizeof(float), sizeof(float))
                    .CopyTo(output.AsSpan(position));
                position += sizeof(float);
            }
            start += checked((int)original.Length);
        }
        Assert.Equal(output.Length, position);
        return output;
    }
}
