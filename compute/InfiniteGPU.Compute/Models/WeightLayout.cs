using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

public sealed record TensorShape(string Name, long[] Dimensions) : IStorageShape
{
    public string? StorageType { get; init; }
    public GgmlType? Encoding { get; init; }
    public GroupedPacking? Packing { get; init; }
    public bool Auxiliary { get; init; }
    public long StorageBytes(int fallbackWidth) => checked(Elements * (StorageType switch
    {
        "U8" or "I8" or "F8_E4M3" => 1, "BF16" or "F16" => 2, "F32" or "U32" or "I32" => 4, "I64" => 8, null => fallbackWidth,
        _ => throw new InvalidDataException("Unknown tensor storage type.")
    }));
    public long Elements => Dimensions.Aggregate(1L, (n, d) => checked(n * d));
}

/// <summary>Names are logical keys only. They are never used as file paths.</summary>
public static partial class WeightLayout
{
    public const string Embedding = "model.embed_tokens.weight";
    public const string Output = "lm_head.weight";
    public const string Normalization = "model.norm.weight";

    public static IEnumerable<TensorShape> ForStage(TransformerShape model, LayerRange layers, bool returnToEmbedding)
    {
        var physical = Sources(model, layers, returnToEmbedding);
        if (layers.Slice is not { } slice) return physical;
        slice.Validate(model);
        return Assigned(physical, model, slice, compact: true);
    }

    // Validate remote headers against the original physical tensors. A provider only
    // has to inspect files that contain at least one of its assigned parameters.
    internal static IEnumerable<TensorShape> RemoteStage(TransformerShape model, LayerRange layers, bool returnToEmbedding)
    {
        var physical = Sources(model, layers, returnToEmbedding);
        if (layers.Slice is not { } slice) return physical;
        slice.Validate(model);
        return Assigned(physical, model, slice, compact: false);
    }

    private static IEnumerable<TensorShape> Sources(TransformerShape model, LayerRange layers, bool returnToEmbedding)
    {
        model.Validate();
        layers.Validate(model.Layers);
        if (returnToEmbedding && !model.Tied) throw new ArgumentException("Only a tied head can reuse the embedding worker.");
        var tensors = Enumerate(model, layers, returnToEmbedding);
        return model.Storage == null ? tensors : model.Storage.Physical(model, tensors);
    }

    internal static IEnumerable<TensorShape> Enumerate(TransformerShape model, LayerRange layers, bool returnToEmbedding)
    {
        if (model.StateSpace is { } state)
        {
            foreach (var tensor in Selective(model, state, layers, returnToEmbedding)) yield return tensor;
            yield break;
        }
        if (model.CrossAttention is { } cross)
        {
            foreach (var tensor in Conditional(model, cross, layers, returnToEmbedding)) yield return tensor;
            yield break;
        }
        if (model.Hybrid is { } hybrid)
        {
            foreach (var tensor in hybrid.Layout.ForStage(layers, returnToEmbedding)) yield return tensor;
            yield break;
        }
        if (model.Gated != null)
        {
            foreach (var tensor in Gated(model, model.Gated, layers)) yield return tensor;
            yield break;
        }
        if (model.Absolute is { } layout)
        {
            foreach (var tensor in PackedAffine(model, layout, layers, returnToEmbedding)) yield return tensor;
            yield break;
        }
        if (model.Scaling is { Stored: true })
        {
            yield return RotaryWeights.Describe(RotaryWeights.Short, model);
            yield return RotaryWeights.Describe(RotaryWeights.Long, model);
        }
        if (layers.Start == 0)
        {
            yield return new(Tokens(model), [model.Vocabulary, model.Width]);
            // Only the input stage hashes token IDs. Other stages get the addresses
            // of their own embedding rows, never another stage's tokens or tables.
            if (model.Delta?.Streams?.Lexical is { } features)
                foreach (int i in features.Layers)
                {
                    var path = FormattableString.Invariant($"{model.LayerRoot}layers.{i}.");
                    foreach (var t in PerLayerIndex(features, path)) yield return t;
                }
        }
        for (int i = layers.Start; i < layers.End; i++)
        {
            var prefix = model.LayerRoot + $"layers.{i}.";
            if (model.Latent?.Loop is { } loop && loop.Start == i)
                for (int cycle = 0; cycle < loop.Cycles; ++cycle)
                {
                    yield return new(loop.Gate(cycle) + "weight", [1, model.Width]);
                    yield return new(loop.Gate(cycle) + "bias", [1]);
                }
            if (model.Delta?.Streams is { } streams)
            {
                if (streams.Lexical is { } lexical && lexical.Applies(i))
                    foreach (var t in PerLayer(lexical, prefix, model.Width, streams.Count)) yield return t;
                foreach (var t in Mixer(prefix + "attn_hyper_connection.", model.Width, streams.Count, streams.Rank, true)) yield return t;
                foreach (var t in Mixer(prefix + "mlp_hyper_connection.", model.Width, streams.Count, streams.Rank, true)) yield return t;
            }
            else
            {
                yield return new(prefix + "input_layernorm.weight", [model.Width]);
                yield return new(prefix + "post_attention_layernorm.weight", [model.Width]);
            }
            if (model.Residuals != null)
            {
                yield return new(prefix + "pre_feedforward_layernorm.weight", [model.Width]);
                yield return new(prefix + "post_feedforward_layernorm.weight", [model.Width]);
            }
            if (model.Delta is { } delta && delta.Recurrent(i))
            {
                foreach (var tensor in Recurrent(delta, prefix, model.Width)) yield return tensor;
            }
            else if (model.Latent is { } latent)
            {
                foreach (var tensor in Latent(model, latent, i, prefix + "self_attn.")) yield return tensor;
            }
            else
            {
                yield return new(prefix + "self_attn.q_proj.weight", [model.ProjectedQueryWidth, model.Width]);
                yield return new(prefix + "self_attn.k_proj.weight", [model.KeyValueWidth, model.Width]);
                yield return new(prefix + "self_attn.v_proj.weight", [model.KeyValueWidth, model.Width]);
                if (model.AttentionBias)
                {
                    yield return new(prefix + "self_attn.q_proj.bias", [model.QueryWidth]);
                    yield return new(prefix + "self_attn.k_proj.bias", [model.KeyValueWidth]);
                    yield return new(prefix + "self_attn.v_proj.bias", [model.KeyValueWidth]);
                }
                if (model.QueryKeyNorm)
                {
                    yield return new(prefix + "self_attn.q_norm.weight", [model.HeadWidth]);
                    yield return new(prefix + "self_attn.k_norm.weight", [model.HeadWidth]);
                }
                if (model.Delta is { Index: { } index } indexed && indexed.Indexed(i))
                {
                    string key = prefix + "self_attn.indexer.";
                    yield return new(key + "index_qk_proj.weight", [(index.Heads + 1L) * index.Channels, model.Width]);
                    yield return new(key + "q_layernorm.weight", [index.Channels]);
                    yield return new(key + "k_layernorm.weight", [index.Channels]);
                }
                if (model.OutputBias) yield return new(prefix + "self_attn.o_proj.bias", [model.Width]);
                yield return new(prefix + "self_attn.o_proj.weight", [model.Width, model.QueryWidth]);
            }
            if (model.Experts is { } experts && experts.Routed(i))
            {
                foreach (var tensor in Experts(experts, i, model)) yield return tensor;
                continue;
            }
            if (model.FeedForwardBias)
            {
                yield return new(prefix + "mlp.gate_proj.bias", [model.Expansion]);
                yield return new(prefix + "mlp.up_proj.bias", [model.Expansion]);
                yield return new(prefix + "mlp.down_proj.bias", [model.Width]);
            }
            yield return new(prefix + "mlp.gate_proj.weight", [model.Expansion, model.Width]);
            yield return new(prefix + "mlp.up_proj.weight", [model.Expansion, model.Width]);
            yield return new(prefix + "mlp.down_proj.weight", [model.Width, model.Expansion]);
        }
        if (layers.End != model.Layers) yield break;
        if (model.Delta?.Streams is { } final)
        {
            foreach (var t in Mixer(model.LayerRoot + "hyper_connection_mixer.", model.Width, final.Count, final.Rank, false))
                yield return t;
        }
        else yield return new(model.LayerRoot + "norm.weight", [model.Width]);
        if (!model.Tied) yield return new(model.HeadName, [model.Vocabulary, model.Width]);
        else if (layers.Start != 0 && !returnToEmbedding) yield return new(Tokens(model), [model.Vocabulary, model.Width]);
    }
}
