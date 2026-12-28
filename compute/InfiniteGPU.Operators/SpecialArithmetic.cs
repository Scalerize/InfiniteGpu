namespace InfiniteGPU.Compute.Operators;

/// <summary>Dense numerical calls whose exceptional values require more than a standard ONNX node.</summary>
public sealed record SpecialArithmetic : PortableOperation
{
    public int Order { get; }
    public float RelativeTolerance { get; }
    public float AbsoluteTolerance { get; }
    public bool EqualNaN { get; }
    public float Epsilon { get; }
    public int Arity { get; }

    public static bool Supports(OperationKind kind) => kind is >= OperationKind.Atan2 and <= OperationKind.LogitGradient or
        OperationKind.GammaGradient or OperationKind.DirichletGradient;

    public SpecialArithmetic(OperationKind kind, long order = 1, float relativeTolerance = 1e-5f,
        float absoluteTolerance = 1e-8f, bool equalNaN = false, float epsilon = -1) : base(kind)
    {
        if (!Supports(kind) || order < (kind == OperationKind.PolyGamma ? 0 : 1) ||
            order > (kind is OperationKind.MvLogGamma or OperationKind.PolyGamma ? 16 : 1) ||
            !(relativeTolerance >= 0 && float.IsFinite(relativeTolerance)) ||
            !(absoluteTolerance >= 0 && float.IsFinite(absoluteTolerance)) ||
            kind != OperationKind.IsClose && (relativeTolerance != 1e-5f || absoluteTolerance != 1e-8f || equalNaN) ||
            !float.IsFinite(epsilon) || kind != OperationKind.LogitGradient && epsilon != -1)
            throw new InvalidDataException("Invalid numerical function parameters.");
        Order = (int)order;
        RelativeTolerance = relativeTolerance;
        AbsoluteTolerance = absoluteTolerance;
        EqualNaN = equalNaN;
        Epsilon = epsilon;
        Arity = kind switch
        {
            OperationKind.LogSigmoidGradient or OperationKind.DirichletGradient => 3,
            OperationKind.GammaGradient => 2,
            OperationKind.LogitGradient or OperationKind.Atan2 or OperationKind.CopySign or OperationKind.NextAfter or
                OperationKind.GammaP or OperationKind.GammaQ or OperationKind.HurwitzZeta or OperationKind.Ldexp or
                OperationKind.IsClose or OperationKind.Gcd or OperationKind.Lcm => 2,
            _ => 1
        };
    }

    public override bool Accepts(int inputs) => inputs == Arity;

    // Conservative scalar-work estimate. All recurrences have fixed iteration caps.
    public int WorkPerElement => Kind switch
    {
        OperationKind.CopySign or OperationKind.SignBit => 1,
        OperationKind.IsClose or OperationKind.LogSigmoidGradient or OperationKind.LogitGradient => 12,
        OperationKind.NextAfter or OperationKind.Ldexp => 4,
        OperationKind.MvLogGamma => 40 * Order,
        OperationKind.GammaGradient or OperationKind.DirichletGradient => 320,
        OperationKind.GammaP or OperationKind.GammaQ => 1024,
        OperationKind.Digamma or OperationKind.LogGamma or OperationKind.Atan2 or OperationKind.SphericalBesselJ0 => 40,
        _ => 128
    };
}
