using System.Security.Cryptography;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Storage;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed partial class HubTransferTests
{
    private sealed record RankFixture(HubRevision Model, byte[] File, WeightSlice[] Weights)
    {
        internal StageDefinition Rank(int index)
        {
            var config = Model.Config;
            int kv = config.NumKeyValueHeads == 1 ? 0 : index;
            return new(config, new(64, 32, SourceWeightBytes: config.SourceWeightBytes, InferenceOnly: true),
                new(0, config.NumHiddenLayers) { Slice = new(index, 3, 2 * index, 2, kv, 1, index * 33, 33) });
        }

        internal static RankFixture Create(int width, bool mixed, bool tied, int kv = 3)
        {
            var config = new DecoderConfig
            {
                ModelType = "qwen3", NumHiddenLayers = 2, HiddenSize = width, IntermediateSize = 99,
                Dtype = "bfloat16", NumAttentionHeads = 6, NumKeyValueHeads = kv, MaxPositionEmbeddings = 128,
                VocabSize = 47, TieWordEmbeddings = tied, AttentionBias = true, MlpBias = true
            };
            var layers = new LayerRange(0, config.NumHiddenLayers);
            if (mixed)
            {
                var codes = WeightLayout.ForStage(config.Shape, layers, false).Select((_, i) =>
                    (byte)(i % 3 == 0 ? GgmlType.F32 : i % 3 == 1 ? GgmlType.Bf16 : GgmlType.F16)).ToArray();
                config = config with { Storage = new(codes, false, false) };
            }
            return From(config);
        }

        internal static RankFixture From(DecoderConfig config)
        {
            var layers = new LayerRange(0, config.NumHiddenLayers);
            var model = new HubRevision("offline/rank", new string('b', 40), false, config);
            var weights = WeightLayout.ForStage(config.Shape, layers, false).Select(t =>
                new WeightSlice(t.Name, "model.safetensors", 0, t.StorageBytes(config.SourceWeightBytes),
                    t.StorageType ?? (config.SourceWeightBytes == 4 ? "F32" : "BF16"), t.Dimensions)).ToArray();
            var metadata = HubClient.CompactHeader(weights);
            var file = new byte[metadata.Length + weights.Sum(t => t.Length)];
            new Random(246).NextBytes(file);
            metadata.CopyTo(file, 0);
            long offset = metadata.Length;
            for (int i = 0; i < weights.Length; ++i)
            {
                weights[i] = weights[i] with { Offset = offset };
                offset += weights[i].Length;
            }
            return new(model, file, weights);
        }

        // Compute the expected native bytes directly from the unsliced fixture.
        // This reference does not use either the window mapping or the downloader.
        internal Dictionary<string, byte[]> Expected(TensorSlice rank)
        {
            var result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            int head = Model.Config.Shape.HeadWidth;
            foreach (var t in Weights)
            {
                string name = t.Name;
                if (rank.Index != 0 && (!name.StartsWith("model.layers.", StringComparison.Ordinal) ||
                    name.EndsWith(".o_proj.bias", StringComparison.Ordinal) ||
                    name.EndsWith(".down_proj.bias", StringComparison.Ordinal))) continue;
                int stride = (int)(t.Length / t.Dimensions[0]);
                int first = 0, rows = (int)t.Dimensions[0], column = 0, take = stride;
                int size = t.DType == "F32" ? 4 : 2;
                if (name.Contains(".q_proj.", StringComparison.Ordinal))
                    (first, rows) = (rank.FirstHead * head, rank.Heads * head);
                else if (name.Contains(".k_proj.", StringComparison.Ordinal) || name.Contains(".v_proj.", StringComparison.Ordinal))
                    (first, rows) = (rank.FirstKeyValueHead * head, rank.KeyValueHeads * head);
                else if (name.Contains(".gate_proj.", StringComparison.Ordinal) || name.Contains(".up_proj.", StringComparison.Ordinal))
                    (first, rows) = (rank.FirstNeuron, rank.Neurons);
                else if (name.EndsWith(".o_proj.weight", StringComparison.Ordinal))
                    (column, take) = (rank.FirstHead * head * size, rank.Heads * head * size);
                else if (name.EndsWith(".down_proj.weight", StringComparison.Ordinal))
                    (column, take) = (rank.FirstNeuron * size, rank.Neurons * size);
                var expected = new byte[rows * take];
                for (int r = 0; r < rows; r++)
                    File.AsSpan((int)t.Offset + (r + first) * stride + column, take).CopyTo(expected.AsSpan(r * take));
                result.Add(name, expected);
            }
            return result;
        }
    }

    [Theory]
    [InlineData(24, false, false, 3)]
    [InlineData(24, true, true, 1)]
    [InlineData(96, true, false, 3)]
    public async Task TensorRanksUseCompactFilesAndIndependentWarmCaches(int width, bool mixed, bool tied, int kv)
    {
        var fixture = RankFixture.Create(width, mixed, tied, kv);
        var handler = new Handler((req, _, _) => Task.FromResult(Slice(req, fixture.File)));
        using var hub = new HubClient(handler);
        using var cache = new TensorCache(_directory, Memory);
        var full = Directory.CreateDirectory(Path.Combine(_directory, "full")).FullName;
        await File.WriteAllBytesAsync(Path.Combine(full, "model.safetensors"), fixture.File);
        var source = new SafeTensorArchive(full);
        for (int index = 0; index < 3; index++)
        {
            var definition = fixture.Rank(index);
            var expected = fixture.Expected(definition.Layers.Slice!);
            var manifest = await cache.ManifestAsync(hub, fixture.Model, definition, default);
            Assert.Equal(expected.Keys.Order(), manifest.Weights.Select(w => w.Slice.Name).Order());
            handler.Requests.Clear();
            var remote = Directory.CreateDirectory(Path.Combine(_directory, $"hub-{index}")).FullName;
            var transfer = await cache.StageHubAsync(hub, manifest, Memory, remote, default);
            long total = expected.Sum(x => (long)x.Value.Length);
            Assert.Equal(total, transfer.AssignedBytes);
            Assert.Equal(total, transfer.DownloadedBytes);
            Assert.Equal(transfer.NetworkBytes, handler.Requests.Sum(r => r.To - r.From + 1));
            Assert.Equal(TensorStorage.Measure(definition.Config.Shape, definition.Config.SourceWeightBytes)
                .NetworkBytes(definition.Layers.Slice!), transfer.NetworkBytes);
            Assert.Equal(total, PipelinePlanner.StoredBytes(definition.Config.Shape, definition.Workload, definition.Layers));
            if (width <= 32)
                Assert.Equal(total, handler.Requests.Sum(r => r.To - r.From + 1));
            else
                Assert.True(handler.Requests.Count <= expected.Count);
            var local = Directory.CreateDirectory(Path.Combine(_directory, $"local-{index}")).FullName;
            await SafeTensorArchive.StageAsync(source, definition, local, default);
            foreach (string directory in new[] { remote, local })
            {
                var compact = new SafeTensorArchive(directory);
                Assert.Equal(expected.Count, compact.Tensors.Count);
                var data = await File.ReadAllBytesAsync(Path.Combine(directory, "model.safetensors"));
                foreach (var tensor in compact.Tensors)
                    Assert.Equal(expected[tensor.Name], data.AsSpan((int)tensor.Offset, (int)tensor.Length).ToArray());
            }
        }

        var hints = TensorCache.ProviderInventory(_directory);
        Assert.Equal(3, hints.Count);
        Assert.All(hints, item => Assert.NotNull(item.Layers.Slice));
        handler.Requests.Clear();
        foreach (int index in new[] { 1, 0, 2 })
        {
            var stage = fixture.Rank(index);
            var manifest = await cache.ManifestAsync(hub, fixture.Model, stage, default);
            var warm = await cache.FetchAsync(hub, manifest, Memory, default, cachedOnly: true);
            Assert.Equal(warm.AssignedBytes, hints.Single(h => h.Layers == stage.Layers).StoredBytes);
            Assert.Equal(0, warm.DownloadedBytes);
            Assert.Equal(0, warm.NetworkBytes);
            foreach (var (name, payload) in fixture.Expected(stage.Layers.Slice!))
                Assert.Equal(payload, await File.ReadAllBytesAsync(cache.Resolve(name).File));
        }
        Assert.Empty(handler.Requests);
        var complete = fixture.Rank(0) with { Layers = new(0, 2) };
        var whole = await cache.ManifestAsync(hub, fixture.Model, complete, default);
        await Assert.ThrowsAsync<InvalidDataException>(() => cache.FetchAsync(hub, whole, Memory, default, cachedOnly: true));
    }

    [Fact]
    public async Task VocabularyWindowsHaveDistinctWarmIndexesForIdenticalSizedIntervals()
    {
        var fixture = RankFixture.Create(24, true, false);
        var handler = new Handler((req, _, _) => Task.FromResult(Slice(req, fixture.File)));
        using var hub = new HubClient(handler);
        using var cache = new TensorCache(_directory, Memory);
        var stage = fixture.Rank(1);
        foreach (int first in new[] { 11, 12, 11 })
        {
            var local = stage with
            {
                Layers = stage.Layers with { Slice = stage.Layers.Slice! with { FirstToken = first, TokenCount = 13 } }
            };
            var manifest = await cache.ManifestAsync(hub, fixture.Model, local, default);
            var acquired = await cache.FetchAsync(hub, manifest, Memory, default, recordProvider: true);
            var original = fixture.Weights.Single(t => t.Name == WeightLayout.Output);
            int row = (int)original.Length / fixture.Model.Config.VocabSize;
            Assert.Equal(fixture.File.AsSpan((int)original.Offset + first * row, row * 13).ToArray(),
                await File.ReadAllBytesAsync(cache.Resolve(WeightLayout.Output).File));
            Assert.Equal(PipelinePlanner.StoredBytes(fixture.Model.Config.Shape, stage.Workload, local.Layers), acquired.AssignedBytes);
        }
        Assert.Equal([11, 12], TensorCache.ProviderInventory(_directory).Select(h => h.Layers.Slice!.FirstToken).Order());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task FeedForwardOnlyRankKeepsOutputRowsAndNoAttentionWeights(bool tied, bool mixed)
    {
        var fixture = RankFixture.Create(24, mixed, tied);
        var config = fixture.Model.Config;
        using var hub = new HubClient(new Handler((req, _, _) => Task.FromResult(Slice(req, fixture.File))));
        var ranges = new LayerRange[]
        {
            new(0, 2) { Slice = new(0, 2, 0, 6, 0, 3, 0, 55) { TokenCount = 13 } },
            new(0, 2) { Slice = new(1, 2, 6, 0, 3, 0, 55, 44) { FirstToken = 13, TokenCount = 34 } }
        };
        var job = fixture.Rank(0).Workload;
        TensorSlice.ValidateGroup(config.Shape, job, ranges);
        var leader = await ReadPrivateArchive(hub, fixture.Model, new(config, job, ranges[0]), 0);
        var follower = await ReadPrivateArchive(hub, fixture.Model, new(config, job, ranges[1]), 1);
        string projection = tied ? WeightLayout.Embedding : WeightLayout.Output;
        Assert.Equal([47L, 24L], leader.Resolve(WeightLayout.Embedding).Dimensions);
        Assert.Equal([tied ? 47L : 13L, 24L], leader.Resolve(projection).Dimensions);
        Assert.Equal([34L, 24L], follower.Resolve(projection).Dimensions);
        Assert.All(follower.Tensors, t => Assert.True(t.Name == projection ||
            t.Name.Contains(".mlp.", StringComparison.Ordinal) ||
            t.Name.EndsWith(".post_attention_layernorm.weight", StringComparison.Ordinal)));
        var original = fixture.Weights.Single(t => t.Name == projection);
        var output = follower.Resolve(projection);
        var data = await File.ReadAllBytesAsync(output.File);
        Assert.Equal(fixture.File.AsSpan((int)(original.Offset + original.Length - output.Length), (int)output.Length).ToArray(),
            data.AsSpan((int)output.Offset, (int)output.Length).ToArray());
    }

    [Fact]
    public async Task JoinedGpt2ProjectionsKeepThreeMatchingPlanesAtEveryRow()
    {
        var config = new DecoderConfig
        {
            ModelType = "gpt2", NumHiddenLayers = 1, HiddenSize = 24, IntermediateSize = 48,
            NumAttentionHeads = 4, MaxPositionEmbeddings = 64, VocabSize = 48, TieWordEmbeddings = true,
            AttentionBias = true, MlpBias = true, Absolute = new("decoder.", "gelu_new")
        };
        var fixture = RankFixture.From(config);
        using var hub = new HubClient(new Handler((req, _, _) => Task.FromResult(Slice(req, fixture.File))));
        var full = Directory.CreateDirectory(Path.Combine(_directory, "full")).FullName;
        await File.WriteAllBytesAsync(Path.Combine(full, "model.safetensors"), fixture.File);
        var source = new SafeTensorArchive(full);
        for (int i = 0; i < 2; i++)
        {
            var range = new LayerRange(0, 1) { Slice = new(i, 2, i * 2, 2, i * 2, 2, i * 24, 24) };
            var stage = new StageDefinition(config, new(16, 8, InferenceOnly: true), range);
            var archive = await ReadPrivateArchive(hub, fixture.Model, stage, i);
            var local = Directory.CreateDirectory(Path.Combine(_directory, $"local-{i}")).FullName;
            await SafeTensorArchive.StageAsync(source, stage, local, default);
            foreach (var compact in new[] { archive, new SafeTensorArchive(local) })
            {
                string path = config.Absolute.Layer(0) + "attn.";
                Assert.Equal(i == 0, compact.Contains(path + "c_proj.bias"));
                foreach (string field in new[] { "weight", "bias" })
                {
                    var weight = compact.Resolve(path + "c_attn." + field);
                    var original = source.Resolve(weight.Name);
                    int count = field == "weight" ? 72 : 3;
                    var localBytes = await File.ReadAllBytesAsync(weight.File);
                    for (int row = 0; row < count; row++)
                        Assert.Equal(fixture.File.AsSpan((int)original.Offset + (2 * row + i) * 48, 48).ToArray(),
                            localBytes.AsSpan((int)weight.Offset + row * 48, 48).ToArray());
                }
            }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CompactTransposedWindowsRespectFragmentedKernelStorage(bool joined)
    {
        const int rows = 8, columns = 24;
        var window = joined ? new TensorWindow(0, 0, 3, 5, ColumnPlanes: 3) : new TensorWindow(2, 4);
        var file = new byte[600];
        var physical = new byte[rows * columns * 2];
        new Random(11).NextBytes(physical);
        physical.AsSpan(0, 137).CopyTo(file.AsSpan(80));
        physical.AsSpan(137).CopyTo(file.AsSpan(313));
        var whole = new WeightSlice("test", "fixture", 80, physical.Length, "F16", [rows, columns])
        {
            SourceLayout = new(true, [new(80, 137), new(313, physical.Length - 137)], -1)
        };
        var slice = window.Select(whole);
        TensorSource.Validate(slice, file.Length);
        using var hub = new HubClient(new Handler((req, _, _) => Task.FromResult(Slice(req, file))));
        using var reader = new HubClient.RangeReader(hub, new("https://huggingface.co/local/test"), slice.Offset,
            TensorSource.End(slice) - 1, file.Length, default);
        Directory.CreateDirectory(_directory);
        await using var target = File.Create(Path.Combine(_directory, "compact"));
        var actual = new byte[slice.Length];
        await new TensorTransfer(reader, slice).CopyAsync((offset, data, _) =>
        {
            data.CopyTo(actual.AsMemory((int)offset));
            return ValueTask.CompletedTask;
        }, target, 0, default);
        int next = 0;
        for (int r = 0; r < rows; r++)
        for (int c = 0; c < columns; c++)
        {
            if (joined ? c % 8 < 3 : r is < 2 or >= 6) continue;
            int offset = 2 * (c * rows + r);
            Assert.Equal(physical[offset], actual[next++]);
            Assert.Equal(physical[offset + 1], actual[next++]);
        }
        Assert.Equal(actual.Length, next);
    }

    [Fact]
    public async Task TruncatedRankIsNotAdvertisedAndOnlyMissingColumnsAreDownloadedAgain()
    {
        var fixture = RankFixture.Create(24, true, false);
        var handler = new Handler((req, _, _) => Task.FromResult(Slice(req, fixture.File)));
        using var hub = new HubClient(handler);
        using var cache = new TensorCache(_directory, Memory);
        var stage = fixture.Rank(2);
        var manifest = await cache.ManifestAsync(hub, fixture.Model, stage, default);
        await cache.FetchAsync(hub, manifest, Memory, default, recordProvider: true);
        const string name = "model.layers.0.mlp.down_proj.weight";
        string path = cache.Resolve(name).File;
        var bytes = fixture.Expected(stage.Layers.Slice!)[name];
        Assert.Equal(Convert.ToHexString(SHA256.HashData(bytes)), Path.GetFileNameWithoutExtension(path));
        await File.WriteAllBytesAsync(path, [0]);
        Assert.Empty(TensorCache.ProviderInventory(_directory));
        handler.Requests.Clear();
        var result = await cache.FetchAsync(hub, manifest, Memory, default, recordProvider: true);
        Assert.Equal(bytes.Length, result.DownloadedBytes);
        Assert.Equal(bytes.Length, handler.Requests.Sum(r => r.To - r.From + 1));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
        Assert.Equal(stage.Layers, Assert.Single(TensorCache.ProviderInventory(_directory)).Layers);
    }

    [Fact]
    public async Task UntrustedColumnStrideIsRejectedBeforeTransfer()
    {
        var fixture = RankFixture.Create(24, false, false);
        var handler = new Handler((req, _, _) => Task.FromResult(Slice(req, fixture.File)));
        using var hub = new HubClient(handler);
        using var cache = new TensorCache(_directory, Memory);
        var manifest = await cache.ManifestAsync(hub, fixture.Model, fixture.Rank(0), default);
        int index = Array.FindIndex(manifest.Weights, w => w.Slice.SourceLayout is { Stride: > 0 });
        var item = manifest.Weights[index];
        manifest.Weights[index] = item with { Slice = item.Slice with { SourceLayout = item.Slice.SourceLayout! with { Stride = 1 } } };
        handler.Requests.Clear();
        await Assert.ThrowsAsync<InvalidDataException>(() => cache.FetchAsync(hub, manifest, Memory, default));
        Assert.Empty(handler.Requests);
    }
}
