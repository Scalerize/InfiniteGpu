namespace InfiniteGPU.Compute.Operators;

/// <summary>FP64 tensor arithmetic with promotion before exponentiation.
/// Scalar constants keep all IEEE 754 bits in the typed descriptor.</summary>
public enum DoubleFunction { Convert, Copy, Power, Base, Exponent }

public sealed record DoubleArithmetic : PortableOperation
{
    public DoubleFunction Function { get; }
    public long LiteralBits { get; }
    public double Literal => BitConverter.Int64BitsToDouble(LiteralBits);

    public DoubleArithmetic(DoubleFunction function, double literal = 0)
        : base(function switch
        {
            DoubleFunction.Convert => OperationKind.Cast,
            DoubleFunction.Copy => OperationKind.Identity,
            _ => OperationKind.Pow
        })
    {
        if (!Enum.IsDefined(function) || !double.IsFinite(literal) ||
            function is not (DoubleFunction.Base or DoubleFunction.Exponent) &&
                BitConverter.DoubleToInt64Bits(literal) != 0)
            throw new InvalidDataException("Invalid real power operand.");
        Function = function;
        LiteralBits = BitConverter.DoubleToInt64Bits(literal);
    }

    public override bool Accepts(int inputs) => inputs == (Function == DoubleFunction.Power ? 2 : 1);
}
