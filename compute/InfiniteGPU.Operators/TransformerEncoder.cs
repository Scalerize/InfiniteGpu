namespace InfiniteGPU.Compute.Operators;

/// <summary>Dense encoder inference. The packed attention and both affine
/// normalizations consume the same operands for pre-norm and post-norm.</summary>
public sealed record TransformerEncoder : PortableOperation
{
    public ProjectedSelfAttention Attention { get; }
    public Normalization Norm { get; }
    public bool NormFirst { get; }
    public bool UseGelu { get; }

    public TransformerEncoder(long width, long heads, bool gelu, bool normFirst, float epsilon)
        : base(OperationKind.TransformerEncoderLayer)
    {
        Attention = new(width, heads);
        Norm = new(OperationKind.LayerNormalization, -1, epsilon, true);
        UseGelu = gelu;
        NormFirst = normFirst;
    }

    public override bool Accepts(int inputs) => inputs == 13;
}
