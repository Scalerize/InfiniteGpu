namespace InfiniteGPU.Compute.Operators;

/// <summary>A dense FP32 analysis window with explicit endpoint and coefficient conventions.</summary>
public sealed record SignalWindow : PortableOperation
{
    public const int KaiserOrder = 32;
    public int Length { get; }
    public bool Periodic { get; }
    public float Alpha { get; }
    public float Beta { get; }
    public int Denominator => Periodic ? Length : Length - 1;

    public static bool Supports(OperationKind kind) => kind is OperationKind.HannWindow or
        OperationKind.HammingWindow or OperationKind.BlackmanWindow or OperationKind.BartlettWindow or
        OperationKind.KaiserWindow;

    public SignalWindow(OperationKind kind, int length, bool periodic, float alpha = 0, float beta = 0)
        : base(kind)
    {
        if (!Supports(kind)) throw new ArgumentOutOfRangeException(nameof(kind));
        if (length is < 1 or > 16777216) throw new ArgumentOutOfRangeException(nameof(length));
        if (!float.IsFinite(alpha) || !float.IsFinite(beta)) throw new ArgumentOutOfRangeException(nameof(alpha));
        if (kind != OperationKind.HammingWindow && alpha != 0 ||
            kind is not (OperationKind.HammingWindow or OperationKind.KaiserWindow) && beta != 0)
            throw new ArgumentException("Unexpected window coefficients.");
        if (kind == OperationKind.KaiserWindow && MathF.Abs(beta) > 20)
            throw new ArgumentOutOfRangeException(nameof(beta));

        Length = length;
        Periodic = periodic;
        Alpha = kind switch
        {
            OperationKind.HannWindow => .5f,
            OperationKind.BlackmanWindow => .42f,
            _ => alpha
        };
        Beta = kind is OperationKind.HannWindow or OperationKind.BlackmanWindow ? .5f : beta;
    }

    public override bool Accepts(int inputs) => inputs == 1;
}
