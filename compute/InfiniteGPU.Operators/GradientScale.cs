namespace InfiniteGPU.Compute.Operators;

public enum GradientScaleStage { Unscale, Overflow, Adjust, Counter }

/// <summary>FP32 gradient scaling with an explicit, immutable Int32 growth counter.</summary>
public sealed record GradientScale : PortableOperation
{
    public GradientScaleStage Stage { get; }
    public float Growth { get; }
    public float Backoff { get; }
    public int Interval { get; }

    public GradientScale(GradientScaleStage stage, float growth = 0, float backoff = 0, int interval = 0)
        : base(OperationKind.GradientScale)
    {
        if (!Enum.IsDefined(stage) || !float.IsFinite(growth) || !float.IsFinite(backoff) ||
            (stage is GradientScaleStage.Adjust or GradientScaleStage.Counter
                ? growth <= 1 || backoff is <= 0 or >= 1 || interval < 1
                : growth != 0 || backoff != 0 || interval != 0))
            throw new InvalidDataException("Invalid scale update.");
        (Stage, Growth, Backoff, Interval) = (stage, growth, backoff, interval);
    }

    public override bool Accepts(int inputs) => Stage switch
    {
        GradientScaleStage.Unscale => inputs == 2,
        GradientScaleStage.Overflow => inputs is >= 2 and <= 63,
        _ => inputs == 3
    };
}
