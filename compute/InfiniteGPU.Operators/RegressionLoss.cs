namespace InfiniteGPU.Compute.Operators;

public enum LossReduction { None, Mean, Sum }

/// <summary>FP32 regression on equal-shaped predictions and targets. Explicit first-order
/// derivatives take the cotangent first and return the prediction gradient.</summary>
public sealed record RegressionLoss : PortableOperation
{
    public LossReduction Reduction { get; }
    public float Transition { get; }
    public bool Gradient => Kind is >= OperationKind.SquaredLossGradient and <= OperationKind.SmoothL1LossGradient;

    public RegressionLoss(OperationKind kind, LossReduction reduction, float transition = 1) : base(kind)
    {
        if (kind is < OperationKind.AbsoluteLoss or > OperationKind.SmoothL1LossGradient || !Enum.IsDefined(reduction) ||
            !(transition > 0) || !float.IsFinite(transition) ||
            kind is OperationKind.AbsoluteLoss or OperationKind.SquaredLoss or OperationKind.SquaredLossGradient &&
                transition != 1)
            throw new InvalidDataException("Invalid regression loss.");
        (Reduction, Transition) = (reduction, transition);
    }

    public override bool Accepts(int inputs) => inputs == (Gradient ? 3 : 2);

    // Dense FP32 intermediates, boolean masks, and scalar initializers before the last node.
    private (int Dense, int Masks, int Constants) Cost => Kind switch
    {
        OperationKind.AbsoluteLoss or OperationKind.SquaredLoss => (2, 0, 0),
        OperationKind.SquaredLossGradient => (2, 0, 1),
        OperationKind.HuberLoss or OperationKind.SmoothL1Loss => (7, 1, 3),
        _ => (3 + (Kind == OperationKind.SmoothL1LossGradient ? 1 : 0) +
            (Reduction == LossReduction.Mean ? 1 : 0), 2, Reduction == LossReduction.Mean ? 3 : 2)
    };

    public long Workspace(int sampleBytes)
    {
        var (dense, masks, constants) = Cost;
        return (long)sampleBytes * dense + sampleBytes / sizeof(float) * masks + sizeof(float) * constants;
    }

    public long Work(int sampleBytes)
    {
        var (dense, masks, _) = Cost;
        return (long)(sampleBytes / sizeof(float)) * (dense + masks + 1);
    }
}
