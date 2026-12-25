using System.Text.Json;
using System.Text.Json.Nodes;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed class ExpertGeometryTests
{
    [Theory]
    [InlineData(ExpertPacking.Separate)]
    [InlineData(ExpertPacking.Numbered)]
    [InlineData(ExpertPacking.Stacked)]
    [InlineData(ExpertPacking.FusedGateUp)]
    public void MixedLayersUseTheirOwnStorageAndActiveElements(ExpertPacking packing)
    {
        const int width = 32, channels = 64, count = 4, selected = 2;
        var (description, weights) = Checkpoint(width, channels, count, selected, packing);
        var config = Bind(description, weights);
        var shape = config.Shape;
        Assert.Equal("de", shape.Experts!.Pattern);
        Assert.Equal(packing, shape.Experts.Packing);
        Assert.Equal(selected, shape.Experts.Selected);
        Assert.Equal(1.25, shape.Experts.Scale);
        long attention = 2 * width + 4 * width * width;
        long first = attention + 3L * width * shape.Expansion;
        long second = attention + count * width + 3L * width * channels * selected;
        Assert.Equal(first, shape.LayerElements(new(0, 1)));
        Assert.Equal(second, shape.LayerElements(new(1, 1)));
        Assert.Equal(first + second, shape.LayerElements(new(0, 2)));
        long stored = weights.Sum(w => w.Length);
        Assert.Equal(stored, PipelinePlanner.ModelBytes(shape, 4));
        var job = new Workload(64, 16, SourceWeightBytes: 2);
        foreach (bool stream in new[] { false, true })
        {
            var mode = job with { StreamWeights = stream };
            long bytes = 0;
            foreach (var range in new[] { new LayerRange(0, 1), new LayerRange(1, 1) })
            {
                var stage = WeightLayout.ForStage(shape, range, false).ToArray();
                long actual = stage.Sum(t => weights.Single(w => w.Name == t.Name).Length);
                Assert.Equal(actual, PipelinePlanner.StoredBytes(shape, mode, range));
                bytes += actual;
            }
            Assert.Equal(stored, bytes);
            var worker = new WorkerOffer("a", 1L << 30, 1e9, 1e9, 0);
            var plan = PipelinePlanner.Plan(shape, mode, [worker]);
            double seconds = 4 * (first + second + shape.EmbeddingElements) / 1e9;
            Assert.Equal(seconds, Assert.Single(plan.Stages).ServiceSeconds, 12);
        }
    }

    [Fact]
    public void ExtraInactiveExpertsOnlyAddRouterMemoryWhenStreamed()
    {
        const int width = 512, channels = 1024, difference = 60;
        var small = Model(4, 2);
        var large = Model(4 + difference, 2);
        var active = Model(4 + difference, 4);
        var range = new LayerRange(1, 1);
        var job = new Workload(64, 16, AdapterRank: 4, SourceWeightBytes: 2) { StreamWeights = true };
        long storedDelta = checked((long)difference * width * (3 * channels + 1) * 2);
        long Stored(TransformerShape model) => PipelinePlanner.StoredBytes(model, job, range);
        long Resident(TransformerShape model, bool stream) =>
            model.Storage!.ResidentBytes(model, range, true, 4, stream);
        long Peak(TransformerShape model) => PipelinePlanner.EstimateBytes(model, job, range);

        Assert.Equal(storedDelta, Stored(large) - Stored(small));
        Assert.Equal(Stored(large), Stored(active));
        Assert.Equal(storedDelta * 2, Resident(large, false) - Resident(small, false));
        Assert.Equal(Resident(small, true), Resident(large, true));
        Assert.Equal(difference * width, large.LayerElements(range) - small.LayerElements(range));
        Assert.Equal(6L * width * channels, active.LayerElements(range) - large.LayerElements(range));
        long perLayerRouter = (2 * job.ChunkTokens * sizeof(float) + 2 * sizeof(int)) * difference;
        Assert.Equal(2 * perLayerRouter, Peak(large) - Peak(small));
        Assert.True(Peak(active) > Peak(large));
        Assert.True(Peak(large) < Resident(large, false));

        static TransformerShape Model(int count, int selected)
        {
            var (description, weights) = Checkpoint(width, channels, count, selected, ExpertPacking.Stacked);
            return Bind(description, weights).Shape;
        }
    }

    [Fact]
    public void MixedLayersRetainOnlyTheTrainingGraphOfTheirOwnFeedForward()
    {
        var (description, weights) = Checkpoint(16, 24, 4, 2, ExpertPacking.Separate);
        var shape = Bind(description, weights).Shape;
        var geometry = shape.Experts!;
        var dense = geometry.ActivationBytes(shape, new(0, 1), 32, true, 100);
        var sparse = geometry.ActivationBytes(shape, new(1, 1), 32, true, 100);
        var both = geometry.ActivationBytes(shape, new(0, 2), 32, true, 100);
        Assert.Equal(Math.Max(dense.Peak, sparse.Peak), both.Peak);
        Assert.Equal(dense.Retained + sparse.Retained, both.Retained);
        Assert.Equal(0, geometry.ActivationBytes(shape, new(0, 2), 32, false, 100).Retained);
        Assert.Equal(sparse, geometry.ActivationBytes(shape with { Expansion = 1024 }, new(1, 1), 32, true, 100));
    }

    [Theory]
    [InlineData("num_experts_per_tok", 0)]
    [InlineData("num_experts_per_tok", 5)]
    [InlineData("num_experts", 5)]
    [InlineData("decoder_sparse_step", 1)]
    [InlineData("moe_intermediate_size", 9)]
    [InlineData("shared_expert_intermediate_size", 2)]
    [InlineData("routed_scaling_factor", -1)]
    public void InvalidRoutingMetadataIsRejectedBeforePlanning(string key, int value)
    {
        var (description, weights) = Checkpoint(8, 12, 4, 2, ExpertPacking.Separate);
        description[key] = value;
        Assert.Throws<InvalidDataException>(() => Bind(description, weights));
    }

    [Fact]
    public void MissingAndExtraExpertParametersAreBothDetected()
    {
        var (description, weights) = Checkpoint(8, 12, 4, 2, ExpertPacking.Separate);
        var gate = weights.First(w => w.Name.EndsWith(".experts.3.gate_proj.weight", StringComparison.Ordinal));
        var failure = Assert.Throws<InvalidDataException>(() => Bind(description, weights.Except([gate]).ToArray()));
        Assert.Contains(gate.Name, failure.Message);
        var bias = gate with { Name = "model.layers.1.mlp.experts.2.gate_proj.bias" };
        Assert.Throws<NotSupportedException>(() => Bind(description, [.. weights, bias]));
        description["scoring_func"] = "custom";
        Assert.Throws<NotSupportedException>(() => Bind(description, weights));
    }

    private static DecoderConfig Bind(JsonObject description, WeightSlice[] weights)
    {
        var binding = TensorSchema.Bind(JsonSerializer.SerializeToElement(description), weights);
        Assert.True(binding.Program.Supports("text-generation"));
        var model = DecoderConfig.Parse(binding.ResolvedConfig!);
        Assert.NotNull(model.Experts);
        return model;
    }

    private static (JsonObject Description, WeightSlice[] Weights) Checkpoint(int width, int channels,
        int count, int selected, ExpertPacking packing)
    {
        var model = new JsonObject
        {
            ["model_type"] = "unpublished_architecture", ["hidden_size"] = width, ["vocab_size"] = 64,
            ["intermediate_size"] = 2 * width, ["num_hidden_layers"] = 2, ["num_attention_heads"] = 2,
            ["max_position_embeddings"] = 128, ["num_experts"] = count, ["num_experts_per_tok"] = selected,
            ["moe_intermediate_size"] = channels, ["decoder_sparse_step"] = 2, ["routed_scaling_factor"] = 1.25
        };
        var tensors = new List<WeightSlice>();
        Add("model.embed_tokens.weight", 64, width);
        Add("model.norm.weight", width);
        Add("lm_head.weight", 64, width);
        for (int layer = 0; layer < 2; ++layer)
        {
            string key = $"model.layers.{layer}.";
            Add(key + "input_layernorm.weight", width);
            Add(key + "post_attention_layernorm.weight", width);
            foreach (string part in new[] { "q", "k", "v", "o" })
                Add(key + "self_attn." + part + "_proj.weight", width, width);
        }
        Add("model.layers.0.mlp.gate_proj.weight", 2 * width, width);
        Add("model.layers.0.mlp.up_proj.weight", 2 * width, width);
        Add("model.layers.0.mlp.down_proj.weight", width, 2 * width);
        bool numbered = packing == ExpertPacking.Numbered;
        string stem = "model.layers.1." + (numbered ? "block_sparse_moe." : "mlp.");
        Add(stem + "gate.weight", count, width);
        stem += "experts.";
        if (packing is ExpertPacking.Stacked or ExpertPacking.FusedGateUp)
        {
            if (packing == ExpertPacking.FusedGateUp) Add(stem + "gate_up_proj", count, 2 * channels, width);
            else
            {
                Add(stem + "gate_proj", count, channels, width);
                Add(stem + "up_proj", count, channels, width);
            }
            Add(stem + "down_proj", count, width, channels);
        }
        else for (int i = 0; i < count; ++i)
        {
            string name = stem + i + ".";
            Add(name + (numbered ? "w1.weight" : "gate_proj.weight"), channels, width);
            Add(name + (numbered ? "w3.weight" : "up_proj.weight"), channels, width);
            Add(name + (numbered ? "w2.weight" : "down_proj.weight"), width, channels);
        }
        return (model, tensors.ToArray());

        void Add(string name, params long[] dimensions)
        {
            bool vector = dimensions.Length == 1;
            long bytes = dimensions.Aggregate(vector ? 4L : 2L, (n, d) => checked(n * d));
            tensors.Add(new(name, "a.safetensors", 0, bytes, vector ? "F32" : "BF16", dimensions));
        }
    }
}
