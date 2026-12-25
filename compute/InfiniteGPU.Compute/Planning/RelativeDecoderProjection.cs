namespace InfiniteGPU.Compute.Planning;

/// <summary>Bucketed relative self-attention. A single learned distance table may serve
/// every layer. Its source element width can differ from the projection weights.</summary>
public sealed record RelativeDecoderProjection(int Buckets, int MaxDistance, bool ScaleOutput, bool Gated,
    bool PerLayerBias, int BiasBytes)
{
    public const string Table = "layer.0.SelfAttention.relative_attention_bias.weight";
    public static string Activation(string projection) => projection switch
    {
        "gated-gelu" => "gelu_new", "gated-silu" => "silu", "gated-relu" => "relu", _ => projection
    };

    internal long SharedElements(int heads) => PerLayerBias ? 0 : checked((long)Buckets * heads);
    internal long BlockElements(TransformerShape model) => checked(
        8L * model.Width * model.QueryWidth + (Gated ? 3L : 2L) * model.Width * model.Expansion +
        3L * model.Width + (PerLayerBias ? (long)Buckets * model.Heads : 0));

    internal void Validate(CrossAttentionGeometry cross)
    {
        if (Buckets < 4 || MaxDistance <= Buckets / 2 || BiasBytes is not (2 or 4) || !cross.VariableRows ||
            cross.AutomaticPrefix != null || cross.PositionOffset != 0 ||
            cross.Biases != "" || !cross.PreNorm || cross.EmbeddingNorm || !cross.FinalNorm ||
            cross.ScaleEmbedding || cross.LogitBias)
            throw new InvalidDataException("Invalid relative decoder geometry.");
    }
}
