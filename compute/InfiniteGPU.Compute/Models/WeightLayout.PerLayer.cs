namespace InfiniteGPU.Compute.Models;

public static partial class WeightLayout
{
    internal static IEnumerable<TensorShape> Mixer(string prefix, int hidden, int streams, int rank, bool inject)
    {
        int width = checked(hidden * streams);
        yield return new(prefix + "hc_norm.weight", [width]);
        yield return new(prefix + "input_mix_weight_down.weight", [rank, width]);
        yield return new(prefix + "input_mix_weight_up.weight", [width, rank]);
        if (inject) yield return new(prefix + "block_inject_weight.weight", [streams, width]);
    }

    internal static IEnumerable<TensorShape> PerLayerIndex(PerLayerEmbedding geometry, string prefix)
    {
        string lookup = prefix + "ple.ple_embedding.";
        yield return new(lookup + "layer_multipliers", [geometry.Order]) { StorageType = "I64" };
        yield return new(lookup + "ngram_heads_offsets", [geometry.Heads]) { StorageType = "I64" };
        yield return new(lookup + "ngram_heads_vocab_sizes", [geometry.Heads]) { StorageType = "I64" };
    }

    internal static IEnumerable<TensorShape> PerLayer(PerLayerEmbedding geometry, string prefix, int hidden, int streams)
    {
        string layer = prefix + "ple.";
        int width = checked(hidden * streams);
        for (int i = 0; i < geometry.Parts; ++i)
            yield return new(geometry.TableName(prefix, i) + ".weight", [geometry.RowsPerPart, geometry.RowWidth]);
        yield return new(layer + "key_proj.weight", [width, geometry.Width]);
        yield return new(layer + "value_proj.weight", [hidden, geometry.Width]);
        yield return new(layer + "norm_conv.weight", [width]);
        yield return new(layer + "norm_query.weight", [width]);
        yield return new(layer + "norm_key.weight", [width]);
        yield return new(layer + "conv1d.weight", [width, 1, geometry.Kernel]);
    }
}
