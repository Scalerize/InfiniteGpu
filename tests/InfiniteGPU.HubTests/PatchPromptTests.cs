using System.Text.Json;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed class PatchPromptTests
{
    private static JsonElement Description(int factor = 2, int imageToken = 13) => JsonSerializer.SerializeToElement(new
    {
        model_type = "unpublished_operation_layout",
        vision_config = new { num_attention_heads = 2 },
        text_config = new { num_attention_heads = 4, max_position_embeddings = 512 },
        scale_factor = factor, image_token_id = imageToken
    });

    private static WeightSlice[] Weights(bool channelsLast, bool tied, string prefix, int width = 64)
    {
        var config = new DecoderConfig
        {
            ModelType = "llama", MaxPositionEmbeddings = 512, NumHiddenLayers = 4, NumAttentionHeads = 4,
            NumKeyValueHeads = 2, HiddenSize = width, IntermediateSize = width * 3, VocabSize = 1024,
            TieWordEmbeddings = tied, Tower = new(prefix, prefix + "lm_head.weight")
        };
        var tensors = new List<WeightSlice>();
        void Add(string name, params long[] shape) =>
            tensors.Add(new(name, "weights", 0, shape.Aggregate(4L, (n, d) => n * d), "F32", shape));

        const string stem = "bundle.vision_model.";
        Add(stem + "embeddings.patch_embedding.weight", channelsLast ? [8, 2, 2, 3] : [8, 3, 2, 2]);
        Add(stem + "embeddings.position_embedding.weight", 16, 8);
        for (int i = 0; i < 2; ++i)
        {
            string key = stem + $"encoder.layers.{i}.";
            foreach (var projection in new[] { "q_proj", "k_proj", "v_proj", "out_proj" })
                Add(key + "self_attn." + projection + ".weight", 8, 8);
            Add(key + "layer_norm1.weight", 8);
            Add(key + "layer_norm2.weight", 8);
            Add(key + "mlp.fc1.weight", 48, 8);
            Add(key + "mlp.fc2.weight", 8, 48);
        }
        Add(stem + "post_layernorm.weight", 8);
        Add("bundle.connector.modality_projection.proj.weight", width, 32);
        foreach (var t in WeightLayout.ForStage(config.Shape, new(0, 4), false)) Add(t.Name, t.Dimensions);
        return tensors.ToArray();
    }

    private static (PipelineLayout Layout, DecoderConfig Decoder) Inspect(WeightSlice[] weights)
    {
        var match = TensorSchema.Bind(Description(), weights);
        Assert.True(match.Program.Supports("image-text-to-text"));
        Assert.True(match.Program.Supports("video-text-to-text"));
        using var root = JsonDocument.Parse(match.ResolvedConfig!);
        var decoder = DecoderConfig.Parse(JsonSerializer.SerializeToUtf8Bytes(root.RootElement.GetProperty("text_config")))
            .BindWeights(weights);
        return (match.Network.Measure(weights, 0, decoder), decoder);
    }

    [Theory]
    [InlineData(true, false, "language_model.")]
    [InlineData(false, true, "model.text_model.")]
    [InlineData(false, false, "custom.model.")]
    public void SeparatesTheTowersByTensorRole(bool channelsLast, bool tied, string root)
    {
        var weights = Weights(channelsLast, tied, root);
        var (layout, decoder) = Inspect(weights);
        Assert.Equal(root, decoder.Tower!.Root);
        Assert.Equal(tied, decoder.Shape.Tied);
        var prompt = Assert.IsType<PatchPrompt>(layout.Network.PatchPrompt);
        Assert.Equal(channelsLast, prompt.ChannelsLast);
        Assert.Equal(48, layout.Network.Expansion);
        Assert.Equal(4, prompt.Boundary);
        Assert.Equal(4, prompt.Rows);
        Assert.Equal(9 + 2 * (20 + 4 * 4 * 64), prompt.TransferBytes(3, 2));
        Assert.Equal(9 + 2 * (24 + 16 * 4 * 8), prompt.TransferBytes(2, 2));
        var input = MediaLayout.ForPatches(prompt, 2);
        input.Validate(decoder.Shape);
        var job = new Workload(256, 8, ReturnToEmbedding: tied) { LeaderMediaFileBytes = prompt.TransferBytes(3, 2) };
        job.Validate(decoder.Shape);
        Assert.Throws<InvalidDataException>(() => (input with { Frames = 129 }).Validate(decoder.Shape));
        Assert.Throws<InvalidDataException>(() => (input with { Width = 96 }).Validate(decoder.Shape));
        Assert.Throws<InvalidDataException>(() => prompt.PromptTokens(129, 128));
        var linear = layout.Encoder(prompt.Boundary);
        Assert.Null(linear.Feedback);
        Assert.Equal(4, linear.Blocks.Length);
        Assert.Throws<ArgumentOutOfRangeException>(() => layout.Encoder(3));
        long language = new LayerRange[] { new(0, 1), new(1, 3) }
            .Sum(range => PipelinePlanner.StoredBytes(decoder.Shape, job, range));
        Assert.Equal(weights.Sum(t => t.Length), language + linear.Blocks.Sum(b => b.Transfer));
        Assert.Equal(language, layout.Blocks[^1].Transfer);
        long[] full = prompt.Workspace(layout.Network, 2, 16, 101, 400);
        long[] small = prompt.Workspace(layout.Network, 2, 1, 101, 400);
        Assert.True(full[1] > small[1]);
        Assert.Equal(full[^1], small[^1]);
        Assert.Equal(layout.Blocks.Length, full.Length);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public void ExhaustsResidentPlacementsBeforeStreamingOneWayGeneration(int generated)
    {
        var weights = Weights(false, false, "model.text_model.", 1024);
        var (layout, _) = Inspect(weights);
        var prompt = layout.Network.PatchPrompt!;
        long[] Workspace(int tile) => prompt.Workspace(layout.Network, 2, tile, 16, 64);
        DevicePlanner Planner(long memory, long disk) => new(layout, 64L << 20, Workspace(32),
            [new(Guid.NewGuid(), memory, disk, 10, 100, 1, false)], 0, 0);
        var budget = new GenerationBudget(prompt.PromptTokens(2, 4), generated, 32);
        long storage = weights.Sum(t => t.Length);
        var normal = Planner(512L << 20, storage).PlanWithTiles(0, 0, 5, 1, budget, Workspace);
        Assert.All(normal.Stages, stage => Assert.Equal(0, stage.StreamFromBytes));
        var small = Planner(128L << 20, storage).PlanWithTiles(0, 0, 5, 1, budget, Workspace);
        Assert.Equal(ProjectionTiles.All, small.Stages[^1].StreamFromBytes);
        Assert.Equal(layout.Blocks.Length, small.Stages[^1].Stage.Range.End);
        Assert.Equal(storage, small.Stages.Sum(stage => stage.Stage.DownloadBytes));
        Assert.All(small.Stages, stage => Assert.True(stage.Stage.MemoryBytes <= 128L << 20));
        Assert.Throws<StageCapacityException>(() => Planner(128L << 20, layout.Blocks[^1].Transfer - 1)
            .PlanWithTiles(0, 0, 5, 1, budget, Workspace));
    }

    [Fact]
    public void UnusableProjectionOrDescriptionIsRejectedDuringSelection()
    {
        var weights = Weights(false, false, "language_model.");
        Assert.Throws<NotSupportedException>(() => TensorSchema.Bind(Description(4), weights));
        Assert.Throws<NotSupportedException>(() => TensorSchema.Bind(Description(imageToken: 1024), weights));
        Assert.Throws<NotSupportedException>(() => TensorSchema.Bind(Description(),
            weights.Where(w => !w.Name.EndsWith("post_layernorm.weight", StringComparison.Ordinal)).ToArray()));
        Assert.Throws<NotSupportedException>(() => TensorSchema.Bind(Description(),
            [.. weights, new("ambiguous.embed_tokens.weight", "other", 0, 16, "F32", [2, 2])]));
    }
}
