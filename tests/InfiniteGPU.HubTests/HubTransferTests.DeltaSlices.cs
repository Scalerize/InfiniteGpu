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
    [InlineData(true, true, true, false)]
    [InlineData(false, true, true, true)]
    [InlineData(false, false, false, false)]
    [InlineData(true, true, false, true)]
    [InlineData(true, true, false, false, true)]
    public async Task RecurrentChannelsKeepQueriesKeysValuesAndConvolutionInSync(
        bool joint, bool rates, bool grouped, bool last, bool indexed = false)
    {
        const string root = "model.language_model.";
        const string recurrent = root + "layers.0.linear_attn.";
        var config = PackedConfig(PackingOrder.FineGrainedFp8, 8, 16, new(2, ScaleLayout.Grid), model: new()
        {
            ModelType = "qwen3", NumHiddenLayers = 2, HiddenSize = 64, IntermediateSize = 128,
            NumAttentionHeads = 4, NumKeyValueHeads = 2, MaxPositionEmbeddings = 128, VocabSize = 48,
            Delta = new(indexed ? "ri" : "ra", 2, 4, 16, 4, 8, joint, rates)
            {
                Prefix = root, RawParameters = true, GroupedProjections = grouped, ChannelsLast = last,
                Index = indexed ? new(8, 16, 2, 4) : null
            }
        });
        Assert.Equal(new TensorAlignment(2, 1, 16), TensorAlignment.For(config.Shape));
        var fixture = RankFixture.From(config);
        FillScales(fixture, 16);
        using var hub = new HubClient(new Handler((req, _, _) => Task.FromResult(Slice(req, fixture.File))));
        for (int i = 0; i < 3; i++)
        {
            int keys = i == 2 ? 0 : 1;
            var slice = new TensorSlice(i, 3, i * 2, keys * 2, i, keys, i * 32, i == 2 ? 64 : 32)
                { FirstToken = i * 16, TokenCount = 16 };
            var stage = new StageDefinition(config, new(16, 8, InferenceOnly: true), new(0, 2) { Slice = slice });
            var archive = await ReadPrivateArchive(hub, fixture.Model, stage, i);
            if (indexed) AssertIndexerPlacement(fixture, archive, i);
            if (keys == 0)
            {
                Assert.DoesNotContain(archive.Tensors, t => t.Name.StartsWith(recurrent, StringComparison.Ordinal));
                continue;
            }
            Assert.Equal([64L, 64L], archive.Resolve(root + "layers.1.self_attn.q_proj.weight").Dimensions);
            Assert.Equal(last ? [64L, 4L, 1L] : new[] { 64L, 1L, 4L }, archive.Resolve(recurrent + "conv1d.weight").Dimensions);
            Assert.Equal([2L], archive.Resolve(recurrent + "A_log").Dimensions);
            Assert.Equal([2L], archive.Resolve(recurrent + "dt_bias").Dimensions);
            Assert.Equal([16L], archive.Resolve(recurrent + "norm.weight").Dimensions);
            Assert.Equal([64L, 32L], archive.Resolve(recurrent + "out_proj.weight").Dimensions);
            foreach (var t in archive.Tensors.Where(t => t.Name.StartsWith(recurrent, StringComparison.Ordinal)))
            {
                var name = t.Name[recurrent.Length..].Split('.')[0];
                if (name == "norm") continue;
                int[] bands = name switch
                {
                    "in_proj_qkvz" when !grouped => [1, 1, 2, 2],
                    "conv1d" or "in_proj_qkv" => [1, 1, 2],
                    "in_proj_ba" when !grouped => [1, 1],
                    "out_proj" => Enumerable.Repeat(1, (int)t.Dimensions[0]).ToArray(),
                    _ => [1]
                };
                await VerifyBands(fixture.File, fixture.Weights.Single(w => w.Name == t.Name), t, i, bands);
            }
        }
    }

    [Fact]
    public async Task RecurrentBandsMatchOfflineStagingAndRejectAnAlteredValueOffset()
    {
        var config = new DecoderConfig
        {
            ModelType = "qwen3", NumHiddenLayers = 1, HiddenSize = 32, IntermediateSize = 64,
            NumAttentionHeads = 4, NumKeyValueHeads = 2, MaxPositionEmbeddings = 128, VocabSize = 48,
            Delta = new("r", 2, 6, 8, 4, 8) { RawParameters = true }
        };
        var count = WeightLayout.ForStage(config.Shape, new(0, 1), false).Count();
        config = config with { Storage = new(Enumerable.Repeat((byte)GgmlType.F32, count).ToArray(), false, false) };
        var fixture = RankFixture.From(config);
        var stage = new StageDefinition(config, new(16, 8, InferenceOnly: true),
            new(0, 1) { Slice = new(1, 2, 2, 2, 1, 1, 32, 32) });
        var full = Directory.CreateDirectory(Path.Combine(_directory, "full")).FullName;
        var local = Directory.CreateDirectory(Path.Combine(_directory, "local")).FullName;
        await File.WriteAllBytesAsync(Path.Combine(full, "model.safetensors"), fixture.File);
        await SafeTensorArchive.StageAsync(new SafeTensorArchive(full), stage, local, default);
        const string name = "model.layers.0.linear_attn.in_proj_qkvz.weight";
        await VerifyBands(fixture.File, fixture.Weights.Single(t => t.Name == name),
            new SafeTensorArchive(local).Resolve(name), 1, [1, 1, 3, 3]);
        var handler = new Handler((req, _, _) => Task.FromResult(Slice(req, fixture.File)));
        using var hub = new HubClient(handler);
        using var cache = new TensorCache(_directory, Memory);
        var manifest = await hub.ReadManifestAsync(fixture.Model, stage, default);
        var complete = await hub.ReadManifestAsync(fixture.Model, stage with { Layers = new(0, 1) }, default);
        await cache.FetchAsync(hub, complete, Memory, default);
        var projected = Directory.CreateDirectory(Path.Combine(_directory, "projected")).FullName;
        handler.Requests.Clear();
        var warm = await cache.StageHubAsync(hub, manifest, Memory, projected, default);
        Assert.Equal(0, warm.NetworkBytes);
        Assert.Empty(handler.Requests);
        await VerifyBands(fixture.File, fixture.Weights.Single(t => t.Name == name),
            new SafeTensorArchive(projected).Resolve(name), 1, [1, 1, 3, 3]);
        var ranges = manifest.Weights.Single(w => w.Slice.Name == name).Slice.SourceLayout!.Parts!;
        ranges[2] = ranges[2] with { Start = ranges[2].Start - 4 };
        handler.Requests.Clear();
        await Assert.ThrowsAsync<InvalidDataException>(() => cache.FetchAsync(hub, manifest, Memory, default));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task TiledGgufValuesFollowTheMatchingKeyAndOutputBlock()
    {
        var metadata = new Dictionary<string, object>
        {
            ["ssm.group_count"] = 2, ["ssm.time_step_rank"] = 4,
            ["ssm.state_size"] = 32, ["ssm.conv_kernel"] = 4
        };
        var data = GgufFile("qwen35", width: 64, metadata: metadata);
        var revision = new string('c', 40);
        using var hub = new HubClient(new Handler((req, _, _) =>
            Task.FromResult(req.RequestUri!.AbsolutePath.StartsWith("/api/", StringComparison.Ordinal)
                ? ManifestReply(revision, data.Length) : Slice(req, data))));
        var model = await hub.ResolveAsync("local/demo", revision, default);
        Assert.Equal(new TensorAlignment(2, 1, 32), TensorAlignment.For(model.Config.Shape));
        var job = new Workload(16, 8, InferenceOnly: true, SourceWeightBytes: model.Config.SourceWeightBytes);
        var all = new StageDefinition(model.Config, job, new(0, model.Config.NumHiddenLayers));
        var source = await hub.ReadManifestAsync(model, all, default);
        for (int i = 0; i < 2; i++)
        {
            var slice = new TensorSlice(i, 2, i * 2, 2, i * 2, 2, i * 32, 32);
            var stage = all with { Layers = all.Layers with { Slice = slice } };
            var archive = await ReadPrivateArchive(hub, model, stage, i);
            foreach (var t in archive.Tensors.Where(t => t.Name.Contains(".linear_attn.", StringComparison.Ordinal)))
            {
                int tiles = t.Name.Split('.')[4] switch
                {
                    "in_proj_qkvz" => 6,
                    "in_proj_ba" or "conv1d" => 4,
                    "decay" or "dt_bias" => 2,
                    "out_proj" => 2 * 64,
                    "norm" => 0,
                    _ => throw new InvalidDataException(t.Name)
                };
                if (tiles == 0) continue;
                await VerifyBands(data, source.Weights.Single(w => w.Slice.Name == t.Name).Slice, t, i,
                    Enumerable.Repeat(1, tiles).ToArray());
            }
        }
    }

    private static async Task VerifyBands(byte[] bytes, WeightSlice source, WeightSlice destination, int rank, int[] bands)
    {
        var target = await File.ReadAllBytesAsync(destination.File);
        Assert.Equal(source.Length / 2, destination.Length);
        int offset = 0, unit = (int)destination.Length / bands.Sum();
        foreach (int band in bands)
        {
            int count = band * unit;
            int start = (int)source.Offset + offset * 2 + rank * count;
            Assert.Equal(bytes.AsSpan(start, count).ToArray(),
                target.AsSpan((int)destination.Offset + offset, count).ToArray());
            offset += count;
        }
        Assert.Equal(destination.Length, offset);
    }
}
