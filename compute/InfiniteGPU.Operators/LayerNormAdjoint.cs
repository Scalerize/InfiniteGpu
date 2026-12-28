namespace InfiniteGPU.Compute.Operators;

/// <summary>First-order affine LayerNorm adjoint from the original mean and reciprocal
/// standard deviation. Inputs are dY, X, Mean, InvStdDev, Scale, Bias, in that order.
/// RMSNorm omits the mean and bias operands and the bias derivative.</summary>
public sealed record LayerNormAdjoint : PortableOperation
{
    public int TrailingRank { get; }
    public int Projection { get; }
    public bool Rms => Kind == OperationKind.RMSNormalizationGradient;

    public LayerNormAdjoint(int trailingRank, int projection = 0, bool rms = false)
        : base(rms ? OperationKind.RMSNormalizationGradient : OperationKind.LayerNormalizationGradient)
    {
        if (trailingRank is < 1 or > 32 || (uint)projection > (rms ? 1u : 2u))
            throw new InvalidDataException("Invalid layer normalization gradient projection.");
        TrailingRank = trailingRank;
        Projection = projection;
    }

    public override bool Accepts(int inputs) => inputs == (Rms ? 4 : 6);
}
