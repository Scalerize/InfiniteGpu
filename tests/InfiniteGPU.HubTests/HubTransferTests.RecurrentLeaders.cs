using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed partial class HubTransferTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlyTheLeaderBlendsRepeatedLatentLayersAndRanksSharedIndices(bool packed)
    {
        string source = Directory.CreateDirectory(Path.Combine(_directory, "latent")).FullName;
        LatentFixture.Write(source, packed);
        var config = DecoderConfig.Read(source, archive: new SafeTensorArchive(source));
        var model = new HubRevision("offline/latent", new string('b', 40), false, config);
        var data = await File.ReadAllBytesAsync(Path.Combine(source, "model.safetensors"));
        using var hub = new HubClient(new Handler((req, _, _) => Task.FromResult(Slice(req, data))));
        var loop = config.Latent!.Loop!;
        int first = TensorAlignment.For(config.Shape)!.Value.Heads;
        for (int i = 0; i < 2; i++)
        {
            int start = i * first, count = i == 0 ? first : 2 - first;
            var slice = new TensorSlice(i, 2, start, count, start, count, i * 8, 8);
            var stage = new StageDefinition(config, new(16, 8, InferenceOnly: true), new(0, 5) { Slice = slice });
            var archive = await ReadPrivateArchive(hub, model, stage, i);
            for (int cycle = 0; cycle < loop.Cycles; ++cycle)
            {
                Assert.Equal(i == 0, archive.Contains(loop.Gate(cycle) + "weight"));
                Assert.Equal(i == 0, archive.Contains(loop.Gate(cycle) + "bias"));
            }
            Assert.Equal(i == 0, archive.Contains(LatentFixture.Root + "layers.3.self_attn.indexer.wq_b.weight"));
            Assert.Equal(count > 0, archive.Contains(LatentFixture.Root + "layers.4.self_attn.kv_b_proj.weight"));
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task OnlyTheLeaderMixesResidualStreamsAndOwnsPrivateNgramTables(bool lexical, bool packed)
    {
        const string prefix = "model.language_model.";
        var features = lexical ? new PerLayerEmbedding([0, 1], 3, 2, 64, 3, 160, 2, 1) : null;
        var config = new DecoderConfig
        {
            ModelType = "qwen3", NumHiddenLayers = 2, HiddenSize = 64, IntermediateSize = 128,
            NumAttentionHeads = 4, NumKeyValueHeads = 2, MaxPositionEmbeddings = 128, VocabSize = 48,
            Delta = new("ri", 2, 4, 16, 4, 8)
            {
                Prefix = prefix, RawParameters = true, Streams = new(4, 8, features), Index = new(8, 16, 2, 4)
            }
        };
        if (packed)
            config = PackedConfig(PackingOrder.FineGrainedFp8, 8, 16, new(2, ScaleLayout.Grid), model: config);
        else
        {
            var types = WeightLayout.ForStage(config.Shape, new(0, 2), false)
                .Select(t => (byte)(t.StorageType == "I64" ? GgmlType.I64 : GgmlType.Bf16)).ToArray();
            config = config with { Storage = new(types, false, false) };
        }
        var fixture = RankFixture.From(config);
        FillScales(fixture, 16);
        using var hub = new HubClient(new Handler((req, _, _) => Task.FromResult(Slice(req, fixture.File))));
        for (int i = 0; i < 3; i++)
        {
            int keys = i == 2 ? 0 : 1;
            var slice = new TensorSlice(i, 3, i * 2, keys * 2, i, keys, i * 32, i == 2 ? 64 : 32);
            var stage = new StageDefinition(config, new(16, 8, InferenceOnly: true), new(0, 2) { Slice = slice });
            var archive = await ReadPrivateArchive(hub, fixture.Model, stage, i);
            Assert.Equal(i == 0 && lexical ? 6 : 0, archive.Tensors.Count(t => t.DType == "I64"));
            Assert.Equal(i == 0 && lexical ? 4 : 0, archive.Tensors.Count(t => PerLayerEmbedding.IsTable(t.Name)));
            foreach (var t in fixture.Weights.Where(t => t.Name.Contains("hyper_connection", StringComparison.Ordinal) ||
                t.Name.Contains(".ple.", StringComparison.Ordinal) || t.Name.Contains(".indexer.", StringComparison.Ordinal)))
            {
                Assert.Equal(i == 0, archive.Contains(t.Name));
                if (i == 0) Assert.Equal(t.Dimensions, archive.Resolve(t.Name).Dimensions);
            }
            if (i == 2) Assert.All(archive.Tensors, t => Assert.Contains(".mlp.", t.Name));
        }
    }
}
