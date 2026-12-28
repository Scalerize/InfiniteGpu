namespace InfiniteGPU.Compute.Operators;

/// <summary>A portable contraction. The PyTorch adapter expands its additional ellipsis rules when ranks are bound.</summary>
public sealed record EinsteinSum : PortableOperation
{
    public EinsteinEquation Equation { get; }

    public EinsteinSum(string equation) : base(OperationKind.Einsum)
    {
        Equation = new EinsteinEquation(equation);
        if (Equation.Arity > 64 || equation.Length > 4096) throw new InvalidDataException("Contraction is too large.");
    }

    public override bool Accepts(int inputs) => inputs == Equation.Arity;

    public static long WorkspaceBytes(long sourceBytes, long largestIntermediate)
    {
        // Allow for source reordering, diagonal extraction, partial reductions and the old and new
        // contraction results with their transposes. The model's input and output buffers are separate.
        if (largestIntermediate > int.MaxValue / sizeof(float))
            throw new InvalidDataException("Contraction intermediate exceeds the tensor limit.");
        return checked(3 * sourceBytes + 4 * sizeof(float) * largestIntermediate);
    }
}
