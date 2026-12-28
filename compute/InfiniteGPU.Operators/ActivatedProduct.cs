namespace InfiniteGPU.Compute.Operators;

/// <summary>GEMM followed by an exact GELU or ReLU, with the addend on the final port.</summary>
public sealed record ActivatedProduct : PortableOperation
{
    public Gemm Product { get; }
    public bool UseGelu { get; }

    public ActivatedProduct(bool useGelu, float alpha = 1, float beta = 1) : base(OperationKind.ActivatedGemm)
    {
        if (alpha == 0 || beta == 0)
            throw new InvalidDataException("A fused product cannot discard an operand.");
        Product = new(false, false, true, alpha, beta);
        UseGelu = useGelu;
    }

    public override bool Accepts(int inputs) => inputs == 3;
}
