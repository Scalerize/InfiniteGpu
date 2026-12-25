using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

public static partial class WeightLayout
{
    public static string Tokens(TransformerShape model) => model.StateSpace != null ? model.StateSpace.Tokens :
        model.Tower != null || model.Delta != null ?
        model.LayerRoot + "embed_tokens.weight" : model.CrossAttention?.Tokens ?? model.Hybrid?.Tokens ?? (model.Gated != null ?
        GatedDecoderGeometry.Language + "embed_tokens.weight" : model.Absolute?.Tokens ?? Embedding);

    private static IEnumerable<TensorShape> PackedAffine(TransformerShape model, AbsoluteProjection layout, LayerRange layers,
        bool returnToEmbedding)
    {
        long size = model.Width, expanded = model.Expansion;
        if (layers.Start == 0)
        {
            yield return new(layout.Tokens, [model.Vocabulary, size]);
            yield return new(layout.Positions, [model.Context, size]);
        }
        for (int i = layers.Start; i < layers.End; i++)
        {
            string path = layout.Layer(i);
            yield return new(path + "ln_1.weight", [size]);
            yield return new(path + "ln_1.bias", [size]);
            yield return new(path + "ln_2.weight", [size]);
            yield return new(path + "ln_2.bias", [size]);
            yield return new(path + "attn.c_attn.weight", [size, 3 * size]);
            yield return new(path + "attn.c_attn.bias", [3 * size]);
            yield return new(path + "attn.c_proj.weight", [size, size]);
            yield return new(path + "attn.c_proj.bias", [size]);
            yield return new(path + "mlp.c_fc.weight", [size, expanded]);
            yield return new(path + "mlp.c_fc.bias", [expanded]);
            yield return new(path + "mlp.c_proj.weight", [expanded, size]);
            yield return new(path + "mlp.c_proj.bias", [size]);
        }
        if (layers.End != model.Layers) yield break;
        yield return new(layout.Norm + "weight", [size]);
        yield return new(layout.Norm + "bias", [size]);
        if (!model.Tied) yield return new(Output, [model.Vocabulary, size]);
        else if (layers.Start != 0 && !returnToEmbedding) yield return new(layout.Tokens, [model.Vocabulary, size]);
    }
}
