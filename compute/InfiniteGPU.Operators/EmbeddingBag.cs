namespace InfiniteGPU.Compute.Operators;

/// <summary>One mean embedding per bag and its bookkeeping. The third and
/// fourth ATen results both contain the counts in mean mode.</summary>
public sealed record EmbeddingBag : PortableOperation
{
    public bool IncludeLastOffset { get; }
    public int Projection { get; }

    public EmbeddingBag(bool includeLastOffset, int projection) : base(OperationKind.EmbeddingBag)
    {
        if ((uint)projection > 3) throw new InvalidDataException("Invalid embedding bag projection.");
        IncludeLastOffset = includeLastOffset;
        Projection = projection;
    }

    public override bool Accepts(int inputs) => inputs == 3;
    public bool Follows(EmbeddingBag previous) => Projection == previous.Projection + 1 &&
        IncludeLastOffset == previous.IncludeLastOffset;
}
