using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

public static partial class WeightLayout
{
    private static IEnumerable<TensorShape> Latent(TransformerShape model, LatentAttentionGeometry latent,
        int layer, string key)
    {
        if (latent.QueryRank == 0)
        {
            yield return new(key + "q_proj.weight", [model.QueryWidth, model.Width]);
            if (model.AttentionBias) yield return new(key + "q_proj.bias", [model.QueryWidth]);
        }
        else
        {
            yield return new(key + "q_a_proj.weight", [latent.QueryRank, model.Width]);
            if (model.AttentionBias) yield return new(key + "q_a_proj.bias", [latent.QueryRank]);
            yield return new(key + "q_a_layernorm.weight", [latent.QueryRank]);
            yield return new(key + "q_b_proj.weight", [model.QueryWidth, latent.QueryRank]);
        }
        long joint = latent.KeyValueRank + latent.Rotary;
        yield return new(key + "kv_a_proj_with_mqa.weight", [joint, model.Width]);
        if (model.AttentionBias) yield return new(key + "kv_a_proj_with_mqa.bias", [joint]);
        yield return new(key + "kv_a_layernorm.weight", [latent.KeyValueRank]);
        yield return new(key + "kv_b_proj.weight", [model.Heads * (latent.Content + latent.Value), latent.KeyValueRank]);
        if (latent.Index is { } index && latent.Indexed(layer))
        {
            string path = key + "indexer.";
            yield return new(path + "wk.weight", [index.Channels, model.Width]);
            yield return new(path + "k_norm.weight", [index.Channels]);
            yield return new(path + "k_norm.bias", [index.Channels]);
            yield return new(path + "wq_b.weight", [index.Heads * index.Channels, latent.QueryRank]);
            yield return new(path + "weights_proj.weight", [index.Heads, model.Width]);
        }
        yield return new(key + "o_proj.weight", [model.Width, model.Heads * latent.Value]);
        if (model.OutputBias) yield return new(key + "o_proj.bias", [model.Width]);
    }
}
