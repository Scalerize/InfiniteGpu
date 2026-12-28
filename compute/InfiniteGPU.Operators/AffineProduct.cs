namespace InfiniteGPU.Compute.Operators;

/// <summary>FP32 product of two vectors, a matrix and vector, or matching matrix batches.
/// The optional third input is the addend. AddBatchSum reduces the batch before adding it.</summary>
public sealed record AffineProduct : PortableOperation
{
    public float Alpha { get; }
    public float Beta { get; }
    public bool Outer => Kind is OperationKind.OuterProduct or OperationKind.AddOuterProduct;
    public bool HasAddend => Kind != OperationKind.OuterProduct;

    public AffineProduct(OperationKind kind, float alpha = 1, float beta = 1) : base(kind)
    {
        if (kind is < OperationKind.OuterProduct or > OperationKind.AddBatchSum ||
            !float.IsFinite(alpha) || !float.IsFinite(beta) || alpha == 0 ||
            !HasAddend && (alpha != 1 || beta != 1))
            throw new InvalidDataException("Invalid affine product or coefficient.");
        (Alpha, Beta) = (alpha, beta);
    }

    public override bool Accepts(int inputs) => inputs == (HasAddend ? 3 : 2);

    /// <summary>Include all graph intermediates, even when a provider can fuse them.</summary>
    public long Workspace(int leftBytes, int rightBytes, int addendBytes, int resultBytes, long batches)
    {
        long bytes = Outer ? sizeof(long) + (long)leftBytes : 0;
        if (Kind == OperationKind.AddMatrixVector) bytes += sizeof(long) + (long)rightBytes + resultBytes;
        if (Kind == OperationKind.AddBatchSum) bytes += sizeof(long) + batches * resultBytes;
        if (!HasAddend) return bytes;
        bytes += resultBytes;
        if (Alpha != 1) bytes += sizeof(float) + (long)resultBytes;
        if (Beta == 0) bytes += sizeof(bool);
        else if (Beta != 1) bytes += sizeof(float) + (long)addendBytes;
        return bytes;
    }
}
