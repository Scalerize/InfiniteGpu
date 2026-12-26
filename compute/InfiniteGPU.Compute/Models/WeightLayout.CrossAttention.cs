using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

public static partial class WeightLayout
{
    private static TensorComponent ConditionalProjection(ReadOnlySpan<char> role, bool bias) => role switch
    {
        "self_attn.q_proj" or "encoder_attn.q_proj" or "layer.0.SelfAttention.q" or "layer.1.EncDecAttention.q"
            => TensorComponent.QueryRows,
        "self_attn.k_proj" or "self_attn.v_proj" or "encoder_attn.k_proj" or "encoder_attn.v_proj" or
            "layer.0.SelfAttention.k" or "layer.0.SelfAttention.v" or "layer.1.EncDecAttention.k" or
            "layer.1.EncDecAttention.v" => TensorComponent.KeyValueRows,
        "self_attn.out_proj" or "encoder_attn.out_proj" or "layer.0.SelfAttention.o" or "layer.1.EncDecAttention.o"
            => bias ? TensorComponent.Leader : TensorComponent.AttentionInputs,
        "self_attn_layer_norm" or "encoder_attn_layer_norm" or "layer.0.layer_norm" or "layer.1.layer_norm"
            => TensorComponent.AttentionShared,
        "layer.0.SelfAttention.relative_attention_bias" => TensorComponent.RelativeBias,
        "fc1" or "layer.2.DenseReluDense.wi" or "layer.2.DenseReluDense.wi_0" or "layer.2.DenseReluDense.wi_1"
            => TensorComponent.FeedForwardRows,
        "fc2" or "layer.2.DenseReluDense.wo" => bias ? TensorComponent.Leader : TensorComponent.FeedForwardInputs,
        "final_layer_norm" or "layer.2.layer_norm" => TensorComponent.Shared,
        _ => throw TensorSource.Invalid()
    };

    private static IEnumerable<TensorShape> Conditional(TransformerShape model, CrossAttentionGeometry cross,
        LayerRange layers, bool returnToEmbedding)
    {
        int width = model.Width;
        if (cross.Relative != null)
        {
            foreach (var t in Relative(model, cross, layers)) yield return t;
            if (layers.End == model.Layers && (!model.Tied || layers.Start != 0 && !returnToEmbedding))
                yield return new(cross.Head, [model.Vocabulary, width]);
            yield break;
        }
        if (layers.Start == 0)
        {
            yield return new(cross.Tokens, [model.Vocabulary, width]);
            if (!cross.Sinusoidal)
                yield return new(cross.Root + "embed_positions.weight", [model.Context + cross.PositionOffset, width]);
            if (cross.EmbeddingNorm)
            {
                yield return new(cross.Root + "layernorm_embedding.weight", [width]);
                yield return new(cross.Root + "layernorm_embedding.bias", [width]);
            }
        }
        for (int layer = layers.Start; layer < layers.End; layer++)
        {
            string root = cross.Layer(layer);
            int i = 0;
            foreach (string role in CrossAttentionGeometry.Projections)
            {
                int output = role == "fc1" ? model.Expansion : width;
                int input = role == "fc2" ? model.Expansion : width;
                long[] dims = role.EndsWith("_norm", StringComparison.Ordinal) ? [width] : [output, input];
                yield return new(root + role + ".weight", dims);
                if (cross.HasBias(layer, i++)) yield return new(root + role + ".bias", [output]);
            }
        }
        if (cross.LogitBias && (returnToEmbedding ? layers.Start == 0 : layers.End == model.Layers))
            yield return new("final_logits_bias", [1, model.Vocabulary]);
        if (layers.End != model.Layers) yield break;
        if (cross.FinalNorm)
        {
            yield return new(cross.Root + "layer_norm.weight", [width]);
            yield return new(cross.Root + "layer_norm.bias", [width]);
        }
        if (!model.Tied || layers.Start != 0 && !returnToEmbedding)
            yield return new(cross.Head, [model.Vocabulary, width]);
    }

    private static IEnumerable<TensorShape> Relative(TransformerShape model, CrossAttentionGeometry cross, LayerRange layers)
    {
        int width = model.Width, hidden = model.QueryWidth;
        var relative = cross.Relative!;
        // The shared table must remain first for the indexed storage and phase planners.
        if (cross.SharedTable is { } table) yield return new(table, [relative.Buckets, model.Heads]);
        if (layers.Start == 0) yield return new(cross.Tokens, [model.Vocabulary, width]);
        for (int layer = layers.Start; layer < layers.End; layer++)
        {
            string block = cross.Layer(layer);
            if (relative.PerLayerBias)
                yield return new(block + RelativeDecoderProjection.Table, [relative.Buckets, model.Heads]);
            foreach (var t in Attention(block + "layer.0.", "SelfAttention.")) yield return t;
            foreach (var t in Attention(block + "layer.1.", "EncDecAttention.")) yield return t;
            yield return new(block + "layer.2.layer_norm.weight", [width]);
            string dense = block + "layer.2.DenseReluDense.";
            if (relative.Gated)
            {
                yield return new(dense + "wi_0.weight", [model.Expansion, width]);
                yield return new(dense + "wi_1.weight", [model.Expansion, width]);
            }
            else yield return new(dense + "wi.weight", [model.Expansion, width]);
            yield return new(dense + "wo.weight", [width, model.Expansion]);
        }
        if (layers.End == model.Layers) yield return new(cross.Root + "final_layer_norm.weight", [width]);

        IEnumerable<TensorShape> Attention(string path, string name)
        {
            yield return new(path + "layer_norm.weight", [width]);
            string root = path + name;
            yield return new(root + "q.weight", [hidden, width]);
            yield return new(root + "k.weight", [hidden, width]);
            yield return new(root + "v.weight", [hidden, width]);
            yield return new(root + "o.weight", [width, hidden]);
        }
    }
}
