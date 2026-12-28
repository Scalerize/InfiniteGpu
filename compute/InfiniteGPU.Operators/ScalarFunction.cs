using System.Numerics;

namespace InfiniteGPU.Compute.Operators;

/// <summary>Scalar expressions used to compute attributes and control decisions before tensor execution.</summary>
public enum ScalarFunction
{
    Absolute, Acos, Acosh, Add, And, Angle, Asin,
    Asinh, Atan, Atan2, Atanh, Boolean, Ceiling, Complex,
    CopySign, Cos, Cosh, Degrees, Divide, DivideRemainder, Equal,
    Exp, ExpM1, Factorial, Floor, FloorDivide, Gcd, Greater,
    GreaterOrEqual, IeeeRemainder, Index, Integer, IsFinite, IsInfinity, IsNaN,
    LeftShift, Less, LessOrEqual, Log, Log10, LogP1, Modulus,
    Multiply, Negate, Not, NotEqual, Or, Polar, Power,
    Radians, RangeLength, Real, Remainder, RightShift, Round, Scale,
    Sin, Sinh, SplitExponent, SplitFraction, Sqrt, Subtract, Tan,
    Tanh, TruncateDivision, Xor, IntegerPower, LogBase, Erf, Erfc,
    Gamma, LogGamma
}

/// <summary>Numeric operation with the narrowing, if any, required at the source return boundary.</summary>
public readonly record struct ScalarCall(ScalarFunction Function, ScalarType ReturnStorage = ScalarType.Unknown);

/// <summary>Never round a 64-bit index through a floating-point representation.</summary>
public readonly record struct ScalarValue
{
    private readonly long _integer;
    private readonly Complex _number;
    public ScalarType Type { get; }

    public ScalarValue(bool value) => (Type, _integer) = (ScalarType.Bool, value ? 1 : 0);
    public ScalarValue(long value) => (Type, _integer) = (ScalarType.Int64, value);
    public ScalarValue(double value) => (Type, _number) = (ScalarType.Float64, new Complex(value, 0));
    public ScalarValue(Complex value) => (Type, _number) = (ScalarType.Complex128, value);

    public bool Boolean => Type == ScalarType.Bool ? _integer != 0 : throw Invalid();
    public long Integer => Type == ScalarType.Int64 ? _integer : throw Invalid();
    public double Real => Type switch
    {
        ScalarType.Int64 or ScalarType.Bool => _integer,
        ScalarType.Float64 => _number.Real,
        _ => throw Invalid()
    };
    public Complex Number => Type == ScalarType.Complex128 ? _number : new(Real, 0);

    private static InvalidOperationException Invalid() => new("Unexpected scalar representation.");
}

public readonly record struct ScalarResult(ScalarValue First, ScalarValue? Second = null);
