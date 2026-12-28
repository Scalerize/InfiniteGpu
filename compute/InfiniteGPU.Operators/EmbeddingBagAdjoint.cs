namespace InfiniteGPU.Compute.Operators;

/// <summary>Dense table derivative for a mean bag, or per-sample coefficients
/// for a weighted sum. A sparse table update is a different result format.</summary>
public sealed record EmbeddingBagAdjoint : PortableOperation
{
    public int? Rows { get; }
    public bool PerSample => Rows == null;
    public int IndexPort => PerSample ? 2 : 1;
    public bool HasOffsets { get; }
    public int OwnerPort => IndexPort + (HasOffsets ? 2 : 1);
    public int CountPort => OwnerPort + 1;

    public EmbeddingBagAdjoint(long? rows, bool hasOffsets = false) : base(OperationKind.EmbeddingBagGradient)
    {
        if (rows is < 1 or > int.MaxValue) throw new InvalidDataException("Invalid embedding table length.");
        Rows = (int?)rows;
        HasOffsets = PerSample || hasOffsets;
    }

    public override bool Accepts(int inputs) => inputs == OwnerPort + (PerSample ? 1 : 3);
}
