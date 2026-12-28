namespace InfiniteGPU.Compute.Operators;

/// <summary>Replace x when x is less than or equal to the threshold. NaNs are preserved.</summary>
public sealed record ValueThreshold : PortableOperation
{
    public float Limit { get; }
    public float Value { get; }

    public ValueThreshold(float limit, float value) : base(OperationKind.Threshold)
    {
        if (!float.IsFinite(limit) || !float.IsFinite(value)) throw new InvalidDataException("Invalid threshold.");
        (Limit, Value) = (limit, value);
    }

    public override bool Accepts(int inputs) => inputs == 1;
}

public sealed record NonFiniteReplacement : PortableOperation
{
    public float NaN { get; }
    public float PositiveInfinity { get; }
    public float NegativeInfinity { get; }

    public NonFiniteReplacement(float nan = 0, float positiveInfinity = float.MaxValue,
        float negativeInfinity = float.MinValue) : base(OperationKind.ReplaceNonFinite)
    {
        if (!float.IsFinite(nan) || !float.IsFinite(positiveInfinity) || !float.IsFinite(negativeInfinity))
            throw new InvalidDataException("Expected finite replacements.");
        (NaN, PositiveInfinity, NegativeInfinity) = (nan, positiveInfinity, negativeInfinity);
    }

    public override bool Accepts(int inputs) => inputs == 1;
}
