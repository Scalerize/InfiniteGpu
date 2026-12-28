namespace InfiniteGPU.Compute.Operators;

/// <summary>Bitwise tensor operations without floating point conversions or promotion.</summary>
public sealed record BitTransform : PortableOperation
{
    public bool ShiftRight { get; }
    public bool Arithmetic { get; }

    public BitTransform(OperationKind kind, bool shiftRight = false, bool arithmetic = false) : base(kind)
    {
        if (!Supports(kind) || kind != OperationKind.BitShift && (shiftRight || arithmetic))
            throw new ArgumentOutOfRangeException(nameof(kind));
        ShiftRight = shiftRight;
        Arithmetic = arithmetic;
    }

    public override bool Accepts(int inputs) => inputs == (Kind == OperationKind.BitwiseNot ? 1 : 2);
    public static bool Supports(OperationKind kind) => kind is OperationKind.BitwiseNot or
        OperationKind.BitwiseAnd or OperationKind.BitwiseOr or OperationKind.BitwiseXor or OperationKind.BitShift;

    public bool Supports(ScalarType type) => Kind == OperationKind.BitShift
        ? type == (Arithmetic ? ScalarType.Int64 : ScalarType.UInt8)
        : type is ScalarType.UInt8 or ScalarType.Int8 or ScalarType.Int32 or ScalarType.Int64;
}
