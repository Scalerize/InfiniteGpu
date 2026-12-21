namespace InfiniteGPU.Compute.Planning;

/// <summary>Dense decoder geometry. All byte counts describe the selected runtime representation, not the download.</summary>
public sealed record TransformerShape(
    int Layers, int Width, int Expansion, int Heads, int KeyValueHeads, int HeadWidth, int Vocabulary,
    int Context, bool Tied, bool AttentionBias, double Theta, double Epsilon)
{
    public int QueryWidth => checked(Heads * HeadWidth);
    public int KeyValueWidth => checked(KeyValueHeads * HeadWidth);
    public long EmbeddingElements => (long)Vocabulary * Width;
    public long BlockElements => checked(2L * Width * (QueryWidth + KeyValueWidth)
        + 3L * Width * Expansion + 2L * Width + (AttentionBias ? QueryWidth + 2L * KeyValueWidth : 0));
    public void Validate()
    {
        if (Layers is < 1 or > 4096 || Width is < 2 or > 131072 || Expansion is < 1 or > 1048576 ||
            Heads is < 1 or > 4096 || HeadWidth is < 2 or > 2048 || HeadWidth % 2 != 0 ||
            KeyValueHeads < 1 || KeyValueHeads > Heads || Heads % KeyValueHeads != 0 ||
            Vocabulary is < 2 or > 2097152 || Context is < 1 or > 16777216 ||
            !double.IsFinite(Theta) || Theta < 1 || !double.IsFinite(Epsilon) || Epsilon is <= 0 or >= 1)
            throw new InvalidDataException("Invalid decoder dimensions, grouped-query heads or normalization settings.");
    }
}

public readonly record struct LayerRange(int Start, int Count)
{
    public int End => checked(Start + Count);
    public void Validate(int layers)
    {
        if (Start < 0 || Count < 1 || Count > layers || Start > layers - Count)
            throw new ArgumentOutOfRangeException(nameof(Count), "Each participant must own at least one complete layer.");
    }
}
