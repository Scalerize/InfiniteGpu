using System.Text.Json;
using System.Text.Json.Nodes;

namespace InfiniteGPU.Compute.Models;

public sealed partial class TensorSchema
{
    private TensorProgram LearnedPositions(string stem)
    {
        bool Flag(string key, bool fallback = false)
        {
            if (!_config.TryGetProperty(key, out var item)) return fallback;
            if (item.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new NotSupportedException(TensorProgram.Incomplete);
            return item.GetBoolean();
        }
        if (Flag("add_cross_attention") || Flag("reorder_and_upcast_attn"))
            throw new NotSupportedException(TensorProgram.Unknown);
        var embedding = Shape(stem + "wte.weight", 2);
        var positions = Shape(stem + "wpe.weight", 2);
        long width = embedding[1];
        string group = stem + "h.";
        int layers = Count(group, ".attn.c_attn.weight");
        long expansion = Shape(group + "0.mlp.c_fc.weight", 2)[1];
        int heads = Number("n_head", Number("num_attention_heads"));
        if (heads < 1 || width % heads != 0 || positions[1] != width) throw new NotSupportedException(TensorProgram.Incomplete);
        Dimension("n_layer", layers);
        Dimension("num_hidden_layers", layers);
        Dimension("n_embd", width);
        Dimension("hidden_size", width);
        Dimension("n_inner", expansion);
        Dimension("intermediate_size", expansion);
        Dimension("num_attention_heads", heads);
        Dimension("num_key_value_heads", heads);
        Dimension("head_dim", width / heads);
        Dimension("vocab_size", embedding[0]);
        Dimension("n_positions", positions[0]);
        Dimension("max_position_embeddings", positions[0]);
        Default("tie_word_embeddings", !Has("lm_head.weight"));
        Default("attention_bias", true);
        Default("mlp_bias", true);
        string activation = _config.TryGetProperty("activation_function", out var function) ? function.GetString()! : "gelu_new";
        Resolved["rms_norm_eps"] = _config.TryGetProperty("layer_norm_epsilon", out var eps) ? eps.GetDouble() : 1e-5;
        Resolved["absolute"] = new JsonObject
        {
            ["prefix"] = stem, ["activation"] = activation,
            ["scale_attention"] = Flag("scale_attn_weights", true),
            ["scale_by_layer"] = Flag("scale_attn_by_inverse_layer_idx")
        };
        return Model("gpt2", "text-generation");
    }
}
