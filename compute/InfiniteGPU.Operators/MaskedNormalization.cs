namespace InfiniteGPU.Compute.Operators;

/// <summary>Explicit full-shape boolean masks use true for excluded logits.
/// Safe softmax instead detects slices consisting solely of negative infinity.</summary>
public sealed record MaskedNormalization : PortableOperation
{
    public long Axis { get; }
    public bool Safe => Kind == OperationKind.SafeSoftmax;
    public bool Gradient => Kind == OperationKind.MaskedSoftmaxGradient;

    public MaskedNormalization(OperationKind kind, long axis) : base(kind)
    {
        if (!Supports(kind)) throw new ArgumentOutOfRangeException(nameof(kind));
        Axis = axis;
    }

    public static bool Supports(OperationKind kind) =>
        kind is OperationKind.SafeSoftmax or OperationKind.MaskedSoftmax or OperationKind.MaskedSoftmaxGradient;

    public override bool Accepts(int inputs) => inputs == (Safe ? 1 : Gradient ? 3 : 2);

    public long Workspace(int bytes, ReadOnlySpan<long> shape)
    {
        if (Axis < -shape.Length || Axis >= shape.Length) throw new InvalidDataException("Invalid softmax axis.");
        long elements = bytes / sizeof(float);
        long slices = elements / shape[(int)(Axis < 0 ? Axis + shape.Length : Axis)];
        // Safe normalization materializes the test, its FP32 cast, a minimum
        // per slice, the boolean condition and the ordinary softmax.
        if (Safe) return elements * 9 + slices * 5 + sizeof(long) + sizeof(float);
        // For backward, suppress masked products before the inner sum and
        // mask the result too. Neither excluded NaNs nor infinities may leak.
        return Gradient ? 4L * bytes + slices * sizeof(float) + sizeof(long) + sizeof(float)
            : (long)bytes + sizeof(float);
    }
}
