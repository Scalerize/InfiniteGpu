using System.Text.Json;
using System.Text.Json.Nodes;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

public sealed partial class TensorSchema
{
    private bool BindResiduals(string prefix, int layers, int width, int head, bool queryKeyNorm)
    {
        bool extra = _tensors.Keys.Any(k => k.StartsWith(prefix, StringComparison.Ordinal) &&
            (k.EndsWith(".pre_feedforward_layernorm.weight", StringComparison.Ordinal) ||
             k.EndsWith(".post_feedforward_layernorm.weight", StringComparison.Ordinal)));
        if (!extra && !_config.TryGetProperty("query_pre_attn_scalar", out _)) return false;
        if (!extra) throw new NotSupportedException(TensorProgram.Incomplete);
        for (int i = 0; i < layers; ++i)
        {
            string root = prefix + i;
            Vector(root + ".input_layernorm.weight", width);
            Vector(root + ".post_attention_layernorm.weight", width);
            Vector(root + ".pre_feedforward_layernorm.weight", width);
            Vector(root + ".post_feedforward_layernorm.weight", width);
            if (queryKeyNorm)
            {
                Vector(root + ".self_attn.q_norm.weight", head);
                Vector(root + ".self_attn.k_norm.weight", head);
            }
            else if (Has(root + ".self_attn.q_norm.weight") || Has(root + ".self_attn.k_norm.weight"))
                throw new NotSupportedException(TensorProgram.Incomplete);
        }
        // The extra normalization vectors alone do not describe the embedding scale, offset
        // convention or activation. Reject incomplete or contradictory operation metadata.
        if (!_config.TryGetProperty("query_pre_attn_scalar", out var scale) || scale.ValueKind != JsonValueKind.Number ||
            !(scale.GetDouble() > 0) || _config.TryGetProperty("use_bidirectional_attention", out var direction) &&
            direction.ValueKind == JsonValueKind.True)
            throw new NotSupportedException(TensorProgram.Unknown);
        string? activation = _config.TryGetProperty("hidden_activation", out var act) && act.ValueKind == JsonValueKind.String
            ? act.GetString() : _config.TryGetProperty("hidden_act", out act) ? act.GetString() : null;
        if (activation == null) throw new NotSupportedException(TensorProgram.Incomplete);

        double localTheta = _config.TryGetProperty("rope_local_base_freq", out var theta) && theta.ValueKind != JsonValueKind.Null
            ? theta.GetDouble() : 10000;
        RotaryScaling? local = null;
        if (_config.TryGetProperty("rope_parameters", out var rope) && rope.ValueKind == JsonValueKind.Object &&
            rope.TryGetProperty("full_attention", out var global))
        {
            Resolved["rope_parameters"] = JsonNode.Parse(global.GetRawText());
            if (rope.TryGetProperty("sliding_attention", out var sliding))
            {
                if (sliding.TryGetProperty("rope_theta", out theta)) localTheta = theta.GetDouble();
                local = RotaryScaling.Read(sliding);
            }
        }
        double? Cap(string key)
        {
            if (!_config.TryGetProperty(key, out var item) || item.ValueKind == JsonValueKind.Null) return null;
            return item.ValueKind == JsonValueKind.Number && item.TryGetDouble(out double cap) && double.IsFinite(cap) && cap > 0
                ? cap : throw new NotSupportedException(TensorProgram.Incomplete);
        }
        var residuals = new ResidualNormalization(queryKeyNorm, activation, Math.Sqrt(width),
            Math.Sqrt(head / scale.GetDouble()), localTheta, local, UnitOffset: true,
            Cap("attn_logit_softcapping"), Cap("final_logit_softcapping"));
        Resolved["residuals"] = JsonSerializer.SerializeToNode(residuals, HybridModel.Options);
        Resolved["hidden_act"] = activation;
        if (!_config.TryGetProperty("layer_types", out var kinds) || kinds.ValueKind == JsonValueKind.Null)
        {
            int interval = Number("sliding_window_pattern", Number("_sliding_window_pattern"));
            if (interval > 0)
                Resolved["layer_types"] = JsonSerializer.SerializeToNode(Enumerable.Range(1, layers)
                    .Select(i => i % interval == 0 ? "full_attention" : "sliding_attention"));
            else if (Number("sliding_window") > 0) throw new NotSupportedException(TensorProgram.Incomplete);
        }
        return true;
    }
}
