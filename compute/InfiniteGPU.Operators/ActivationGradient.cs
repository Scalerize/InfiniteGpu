using static InfiniteGPU.Compute.Operators.OperationKind;

namespace InfiniteGPU.Compute.Operators;

/// <summary>First-order, pointwise derivative. Operand zero is the upstream gradient,
/// operand one the forward input, or its result for sigmoid, tanh and EluResultGradient.</summary>
public sealed record ActivationGradient : PortableOperation
{
    internal float? AlphaParameter { get; }
    internal float? BetaParameter { get; }
    public float Alpha => AlphaParameter.GetValueOrDefault();
    public float Beta => BetaParameter.GetValueOrDefault();
    public bool UsesNoise => Kind == RReluGradient && !AlphaParameter.HasValue;

    public ActivationGradient(OperationKind kind, float? alpha = null, float? beta = null) : base(kind)
    {
        (float? First, float? Second) defaults = kind switch
        {
            ThresholdGradient => (0f, (float?)null),
            LeakyReluGradient => (.01f, null),
            RReluGradient => (alpha, null),
            HardTanhGradient => (-1f, 1f),
            ShrinkGradient => (.5f, null),
            EluGradient or EluResultGradient => (1f, null),
            SoftplusGradient => (1f, 20f),
            HardSigmoidGradient or HardSwishGradient or SigmoidGradient or TanhGradient or
                SwishGradient or MishGradient or GeluGradient or TanhGeluGradient => (null, null),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        AlphaParameter = alpha ?? defaults.First;
        BetaParameter = beta ?? defaults.Second;
        if (alpha.HasValue && !defaults.First.HasValue || beta.HasValue && !defaults.Second.HasValue ||
            !float.IsFinite(Alpha) || !float.IsFinite(Beta) ||
            kind == HardTanhGradient && Alpha > Beta || kind is ShrinkGradient or EluResultGradient && Alpha < 0 ||
            kind == SoftplusGradient && Alpha <= 0)
            throw new InvalidDataException("Invalid activation derivative parameters.");
    }

    public override bool Accepts(int inputs) => inputs == (Kind == RReluGradient ? 3 : 2);
}
