using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

public sealed record TensorShape(string Name, long[] Dimensions)
{
    public long Elements => Dimensions.Aggregate(1L, (n, d) => checked(n * d));
}

/// <summary>Names are logical keys only. They are never used as file paths.</summary>
public static class WeightLayout
{
    public const string Embedding = "model.embed_tokens.weight";
    public const string Output = "lm_head.weight";
    public const string Normalization = "model.norm.weight";

    public static IEnumerable<TensorShape> ForStage(TransformerShape model, LayerRange layers, bool returnToEmbedding)
    {
        model.Validate();
        layers.Validate(model.Layers);
        if (returnToEmbedding && !model.Tied) throw new ArgumentException("Only a tied head can reuse the embedding worker.");
        if (layers.Start == 0) yield return new(Embedding, [model.Vocabulary, model.Width]);
        for (int i = layers.Start; i < layers.End; i++)
        {
            var prefix = $"model.layers.{i}.";
            yield return new(prefix + "input_layernorm.weight", [model.Width]);
            yield return new(prefix + "post_attention_layernorm.weight", [model.Width]);
            yield return new(prefix + "self_attn.q_proj.weight", [model.QueryWidth, model.Width]);
            yield return new(prefix + "self_attn.k_proj.weight", [model.KeyValueWidth, model.Width]);
            yield return new(prefix + "self_attn.v_proj.weight", [model.KeyValueWidth, model.Width]);
            if (model.AttentionBias)
            {
                yield return new(prefix + "self_attn.q_proj.bias", [model.QueryWidth]);
                yield return new(prefix + "self_attn.k_proj.bias", [model.KeyValueWidth]);
                yield return new(prefix + "self_attn.v_proj.bias", [model.KeyValueWidth]);
            }
            yield return new(prefix + "self_attn.o_proj.weight", [model.Width, model.QueryWidth]);
            yield return new(prefix + "mlp.gate_proj.weight", [model.Expansion, model.Width]);
            yield return new(prefix + "mlp.up_proj.weight", [model.Expansion, model.Width]);
            yield return new(prefix + "mlp.down_proj.weight", [model.Width, model.Expansion]);
        }
        if (layers.End != model.Layers) yield break;
        yield return new(Normalization, [model.Width]);
        if (!model.Tied) yield return new(Output, [model.Vocabulary, model.Width]);
        else if (layers.Start != 0 && !returnToEmbedding) yield return new(Embedding, [model.Vocabulary, model.Width]);
    }
}
