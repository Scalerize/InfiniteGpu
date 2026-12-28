namespace InfiniteGPU.Compute.Operators;

/// <summary>Dense, batch-first self-attention with a packed input projection,
/// explicit output projection, and optional per-head or averaged probabilities.</summary>
public sealed record ProjectedSelfAttention : PortableOperation
{
    public int Width { get; }
    public int Heads { get; }
    public bool AverageWeights { get; }
    public bool ReturnWeights { get; private init; }

    public ProjectedSelfAttention(long width, long heads, bool averageWeights = true)
        : base(OperationKind.SelfAttention)
    {
        if (width is <= 0 or > int.MaxValue || heads is <= 0 or > int.MaxValue || width % heads != 0)
            throw new InvalidDataException("A whole number of channels is required per head.");
        Width = (int)width;
        Heads = (int)heads;
        AverageWeights = averageWeights;
    }

    public ProjectedSelfAttention Weights() => this with { ReturnWeights = true };
    public override bool Accepts(int inputs) => inputs == 7;
}
