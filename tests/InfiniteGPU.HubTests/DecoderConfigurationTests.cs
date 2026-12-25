using System.Text;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed class DecoderConfigurationTests
{
    private static DecoderConfig Parse(string kind, string details) => DecoderConfig.Parse(Encoding.UTF8.GetBytes($$"""
        {"model_type":"{{kind}}","num_hidden_layers":3,"num_attention_heads":8,"num_key_value_heads":2,
         "head_dim":16,"hidden_size":64,"intermediate_size":220,"max_position_embeddings":4096,
         "vocab_size":111,"tie_word_embeddings":true,{{details}} }
        """));

    [Fact]
    public void NormalizedQueriesAndKeysMatchActualStorage()
    {
        var config = Parse("qwen3", """ "attention_bias":true,"mlp_bias":true """);
        var shape = config.Shape;
        var layer = WeightLayout.ForStage(shape, new(1, 1), false).ToArray();
        Assert.Equal(shape.BlockElements, layer.Sum(t => t.Elements));
        Assert.Equal(16L, layer.Single(t => t.Name.EndsWith("q_norm.weight", StringComparison.Ordinal)).Elements);
        Assert.Equal(16L, layer.Single(t => t.Name.EndsWith("k_norm.weight", StringComparison.Ordinal)).Elements);
    }

    [Fact]
    public void LayerWindowPatternIsPartOfStageIdentity()
    {
        var standard = Parse("mistral", """ "sliding_window":null """);
        var sliding = Parse("mistral", """ "sliding_window":64 """);
        var mixed = Parse("qwen3", """ "sliding_window":64,"layer_types":["full_attention","sliding_attention","full_attention"] """);
        Assert.Equal(0, standard.Shape.WindowFor(2));
        Assert.Equal(64, sliding.Shape.WindowFor(2));
        Assert.Equal(64, mixed.Shape.WindowFor(1));
        Assert.Equal(0, mixed.Shape.WindowFor(2));
        Assert.NotEqual(standard.Shape, sliding.Shape);
        Assert.Throws<NotSupportedException>(() => Parse("qwen3", """ "layer_types":["unrecognized"] """));
    }

    [Fact]
    public void ScaledRotaryFrequenciesPreserveWavelengthBands()
    {
        var llama = Parse("llama", """
            "rope_parameters":{"rope_type":"llama3","rope_theta":500000,"factor":8,"low_freq_factor":1,
            "high_freq_factor":4,"original_max_position_embeddings":8192}
            """).Shape;
        Assert.Equal(500000d, llama.Theta);
        Assert.Equal(1d, llama.Scaling!.Frequency(llama, 0, 1));
        Assert.Equal(0.00001 / 8, llama.Scaling.Frequency(llama, 7, 0.00001));
        double middle = 2.5 * Math.Tau / 8192;
        Assert.Equal(middle * (0.5 + 0.5 / 8), llama.Scaling.Frequency(llama, 4, middle), 12);
        var linear = Parse("llama", """ "rope_scaling":{"type":"linear","factor":2} """).Shape;
        Assert.Equal(0.25, linear.Scaling!.Frequency(linear, 1, 0.5));
        Assert.Throws<InvalidDataException>(() => Parse("llama", """ "rope_scaling":{"type":"linear","factor":0} """));
    }
}
