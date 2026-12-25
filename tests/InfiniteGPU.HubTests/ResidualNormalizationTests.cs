using System.Text.Json;
using System.Text.Json.Nodes;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed class ResidualNormalizationTests
{
    private static DecoderConfig Expected(bool qk = true) => new()
    {
        ModelType = ResidualNormalization.Implementation, NumHiddenLayers = 4, NumAttentionHeads = 4,
        HiddenSize = 128, HeadDim = 32, IntermediateSize = 384, VocabSize = 500, NumKeyValueHeads = 2,
        TieWordEmbeddings = true, MaxPositionEmbeddings = 512, SlidingWindow = 8, RopeTheta = 1_000_000,
        LayerTypes = ["sliding_attention", "full_attention", "sliding_attention", "full_attention"],
        HiddenAct = "gelu_pytorch_tanh",
        Residuals = new(qk, "gelu_pytorch_tanh", Math.Sqrt(128), 0.5, 8000, null, UnitOffset: true)
    };

    private static JsonObject Description => new()
    {
        ["model_type"] = "bespoke", ["num_attention_heads"] = 4, ["max_position_embeddings"] = 512,
        ["sliding_window"] = 8, ["_sliding_window_pattern"] = 2, ["hidden_activation"] = "gelu_pytorch_tanh",
        ["query_pre_attn_scalar"] = 128, ["rope_theta"] = 1_000_000, ["rope_local_base_freq"] = 8000
    };

    private static WeightSlice[] Weights(DecoderConfig expected) =>
        WeightLayout.ForStage(expected.Shape, new(0, 4), false)
            .Select(t => new WeightSlice(t.Name, "part", 0, t.StorageBytes(2), "BF16", t.Dimensions)).ToArray();

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void DerivesOperationsAndTransferCostFromAllNorms(bool qk, bool nested)
    {
        var config = Description;
        if (nested)
        {
            config["rope_parameters"] = new JsonObject
            {
                ["full_attention"] = new JsonObject { ["rope_theta"] = 1_000_000, ["rope_type"] = "default" },
                ["sliding_attention"] = new JsonObject { ["rope_theta"] = 8000, ["rope_type"] = "default" }
            };
            config.Remove("rope_theta");
            config.Remove("rope_local_base_freq");
        }
        var expected = Expected(qk);
        var weights = Weights(expected);
        var binding = TensorSchema.Bind(JsonSerializer.SerializeToElement(config), weights);
        var model = DecoderConfig.Parse(binding.ResolvedConfig!).BindWeights(weights);
        Assert.Equal(expected.Shape.Residuals, model.Shape.Residuals);
        Assert.Equal(expected.Shape.Theta, model.Shape.Theta);
        Assert.Equal("sfsf", model.Shape.WindowPattern);
        Assert.True(model.Shape.Tied);
        long total = weights.Sum(t => t.Length);
        Assert.Equal(total, PipelinePlanner.ModelBytes(model.Shape, model.SourceWeightBytes));
        var job = new Workload(64, 8, SourceWeightBytes: 2, ReturnToEmbedding: true);
        Assert.Equal(total, new LayerRange[] { new(0, 1), new(1, 2), new(3, 1) }
            .Sum(range => PipelinePlanner.StoredBytes(model.Shape, job, range)));
    }

    [Theory]
    [InlineData("pre_feedforward_layernorm")]
    [InlineData("post_feedforward_layernorm")]
    [InlineData("self_attn.q_norm")]
    [InlineData("self_attn.k_norm")]
    [InlineData("all")]
    public void IncompleteBranchCannotBecomeAnOrdinaryAttentionBlock(string remove)
    {
        var weights = Weights(Expected()).Where(w => remove == "all" ?
            !w.Name.EndsWith("_feedforward_layernorm.weight", StringComparison.Ordinal) :
            w.Name != $"model.layers.2.{remove}.weight").ToArray();
        Assert.Throws<NotSupportedException>(() => TensorSchema.Bind(JsonSerializer.SerializeToElement(Description), weights));
    }

    [Theory]
    [InlineData("attn_logit_softcapping", false)]
    [InlineData("final_logit_softcapping", true)]
    public void PlansExtraMemoryOnlyForTheConfiguredOperation(string key, bool vocabulary)
    {
        var config = Description;
        config[key] = 2.5;
        var expected = Expected(false);
        var weights = Weights(expected);
        var binding = TensorSchema.Bind(JsonSerializer.SerializeToElement(config), weights);
        var shape = DecoderConfig.Parse(binding.ResolvedConfig!).BindWeights(weights).Shape;
        Assert.Equal(vocabulary ? null : 2.5, shape.Residuals!.AttentionCap);
        Assert.Equal(vocabulary ? 2.5 : null, shape.Residuals.FinalCap);
        // A single prefill isolates the training peak from queued evaluation chunks.
        var job = new Workload(32, 32, AdapterRank: 4, SourceWeightBytes: 2, ReturnToEmbedding: true);
        long Difference(LayerRange layers) => PipelinePlanner.EstimateBytes(shape, job, layers) -
            PipelinePlanner.EstimateBytes(shape with { Residuals = expected.Residuals }, job, layers);
        Assert.True(Difference(new(0, 2)) > 0);
        Assert.Equal(vocabulary, Difference(new(2, 2)) == 0);
        config[key] = -1;
        Assert.Throws<NotSupportedException>(() => TensorSchema.Bind(JsonSerializer.SerializeToElement(config), weights));
    }

    [Theory]
    [InlineData("query_pre_attn_scalar")]
    [InlineData("_sliding_window_pattern")]
    [InlineData("hidden_activation")]
    public void MissingOperationMetadataIsRefusedAtSelection(string remove)
    {
        var config = Description;
        config.Remove(remove);
        Assert.Throws<NotSupportedException>(() => TensorSchema.Bind(JsonSerializer.SerializeToElement(config), Weights(Expected())));
    }
}
