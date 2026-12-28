namespace InfiniteGPU.Compute.Operators;

/// <summary>Multi-class or multi-label margin. Multi-label targets use a -1 terminator.
/// The mask projection and backward input are dense indicators of the selected labels.</summary>
public sealed record MarginObjective : PortableOperation
{
    public LossReduction Reduction { get; }
    public bool Multiple { get; }
    public bool Weighted { get; }
    public bool Squared { get; }
    public float Margin { get; }
    public bool Gradient => Kind == OperationKind.MarginGradient;
    public bool Mask => Kind == OperationKind.MarginTargets;

    public static bool Supports(OperationKind kind) =>
        kind is OperationKind.MarginObjective or OperationKind.MarginGradient or OperationKind.MarginTargets;

    public MarginObjective(OperationKind kind, LossReduction reduction, bool multiple = false,
        bool weighted = false, bool squared = false, float margin = 1) : base(kind)
    {
        if (!Supports(kind) || !Enum.IsDefined(reduction) || !float.IsFinite(margin) ||
            multiple && (weighted || squared || margin != 1) || !multiple && Mask)
            throw new InvalidDataException("Invalid margin loss settings.");
        Reduction = reduction;
        Multiple = multiple;
        Weighted = weighted;
        Squared = squared;
        Margin = margin;
    }

    public override bool Accepts(int inputs) =>
        inputs == (Gradient ? 3 : 2) + (Weighted || Gradient && Multiple ? 1 : 0);
}
