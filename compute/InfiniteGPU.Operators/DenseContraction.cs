using static InfiniteGPU.Compute.Operators.OperationKind;

namespace InfiniteGPU.Compute.Operators;

/// <summary>Ordered products without scalar promotion or implicit layout changes.</summary>
public sealed record DenseContraction : PortableOperation
{
    // An omitted axis means the first three-element extent for torch.cross.
    // The default of torch.linalg.cross is bound to -1 by the source adapter.
    public long? Axis { get; }

    public DenseContraction(OperationKind kind, long? axis = null) : base(kind)
    {
        if (!Supports(kind) || axis.HasValue && kind != CrossProduct)
            throw new InvalidDataException("Invalid product or axis.");
        Axis = axis;
    }

    public static bool Supports(OperationKind kind) =>
        kind is CrossProduct or KroneckerProduct or BilinearProduct or MultiDot;

    public override bool Accepts(int inputs) => Kind switch
    {
        BilinearProduct => inputs is 3 or 4,
        MultiDot => inputs is >= 2 and <= 64,
        _ => inputs == 2
    };
}
