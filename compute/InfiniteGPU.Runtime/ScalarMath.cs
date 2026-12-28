using InfiniteGPU.Compute.Operators;
using C = System.Numerics.Complex;
using static InfiniteGPU.Compute.Operators.ScalarFunction;
using V = InfiniteGPU.Compute.Operators.ScalarValue;

namespace InfiniteGPU.Runtime;

/// <summary>Scalar-only evaluation. No tensor, device state or implicit data transfer is accepted here.</summary>
public static partial class ScalarMath
{
    public static ScalarResult Evaluate(ScalarCall call, ReadOnlySpan<V> arguments)
    {
        var result = Evaluate(call.Function, arguments);
        return call.ReturnStorage switch
        {
            ScalarType.Unknown => result,
            ScalarType.Float32 when result is { First.Type: ScalarType.Float64, Second: null } =>
                new(new V((double)(float)result.First.Real)),
            ScalarType.Int32 when result is { First.Type: ScalarType.Int64, Second: null } =>
                new(new V((long)checked((int)result.First.Integer))),
            _ => throw Invalid()
        };
    }

    public static ScalarResult Evaluate(ScalarFunction function, ReadOnlySpan<V> arguments)
    {
        foreach (var value in arguments)
            if (value.Type == ScalarType.Unknown) throw Invalid();
        return arguments switch
        {
            [var value] => Unary(function, value),
            [var a, var b] => Binary(function, a, b),
            [var a, var b, var c] when function == RangeLength => new(new V(Length(a.Integer, b.Integer, c.Integer))),
            [var a, var b, var c] when function == ScalarFunction.Index => new(new V(checked(b.Integer + a.Integer * c.Integer))),
            _ => throw Invalid()
        };
    }

    private static ScalarResult Unary(ScalarFunction f, V a)
    {
        if (f == ScalarFunction.Boolean) return new(new V(a.Number != C.Zero));
        if (f == Integer) return new(new V(a.Type == ScalarType.Int64 ? a.Integer : checked((long)a.Real)));
        if (f == Real) return new(new V(a.Real));
        if (f == Complex) return new(new V(a.Number));
        if (f == Not) return new(new V(!a.Boolean));
        if (f == IsFinite) return new(new V(C.IsFinite(a.Number)));
        if (f == IsNaN) return new(new V(double.IsNaN(a.Number.Real) || double.IsNaN(a.Number.Imaginary)));
        if (f == IsInfinity) return new(new V(C.IsInfinity(a.Number)));
        if (f == Angle) return new(new V(a.Number.Phase));
        if (a.Type == ScalarType.Complex128)
            return new(new V(ComplexUnary(f, a.Number)));
        if (f == Factorial) return new(new V(FactorialOf(a.Integer)));
        if (a.Type == ScalarType.Int64 && f is Floor or Ceiling or Negate)
            return new(f == Negate ? new V(checked(-a.Integer)) : a);
        double x = a.Real;
        if (f == Floor) return new(new V(checked((long)Math.Floor(x))));
        if (f == Ceiling) return new(new V(checked((long)Math.Ceiling(x))));
        if (f == SplitExponent)
        {
            int power = x == 0 || !double.IsFinite(x) ? 0 : Math.ILogB(x) + 1;
            return new(new V(Math.ScaleB(x, -power)), new V((long)power));
        }
        if (f == SplitFraction)
        {
            double integer = Math.Truncate(x);
            double fraction = double.IsInfinity(x) ? 0 : x - integer;
            return new(new V(Math.CopySign(fraction, x)), new V(integer));
        }

        return new(new V(f switch
        {
            Erf => ErrorFunction(x), Erfc => ErrorFunction(x, complement: true),
            Gamma => GammaFunction(x, logarithmic: false), LogGamma => GammaFunction(x, logarithmic: true),
            Absolute => Math.Abs(x), Negate => -x, Round => Math.Round(x, MidpointRounding.ToEven),
            Degrees => x * (180 / Math.PI), Radians => x * (Math.PI / 180),
            Exp => Math.Exp(x), ExpM1 => double.ExpM1(x), LogP1 => double.LogP1(x),
            Log => Math.Log(x), Log10 => Math.Log10(x), Sqrt => Math.Sqrt(x),
            Cos => Math.Cos(x), Sin => Math.Sin(x), Tan => Math.Tan(x),
            Cosh => Math.Cosh(x), Sinh => Math.Sinh(x), Tanh => Math.Tanh(x),
            Acos => Math.Acos(x), Asin => Math.Asin(x), Atan => Math.Atan(x),
            Acosh => Math.Acosh(x), Asinh => Math.Asinh(x), Atanh => Math.Atanh(x),
            _ => throw Invalid()
        }));
    }

    private static C ComplexUnary(ScalarFunction f, C x) => f switch
    {
        Negate => -x, Exp => C.Exp(x), Log => C.Log(x), Log10 => C.Log10(x), Sqrt => C.Sqrt(x),
        Cos => C.Cos(x), Sin => C.Sin(x), Tan => C.Tan(x),
        Cosh => C.Cosh(x), Sinh => C.Sinh(x), Tanh => C.Tanh(x),
        Acos => C.Acos(x), Asin => C.Asin(x), Atan => C.Atan(x),
        Asinh => -C.ImaginaryOne * C.Asin(C.ImaginaryOne * x),
        Atanh => -C.ImaginaryOne * C.Atan(C.ImaginaryOne * x),
        Acosh => C.Log(x + C.Sqrt(x + C.One) * C.Sqrt(x - C.One)),
        _ => throw Invalid()
    };

    private static NotSupportedException Invalid() =>
        new("The operation is not defined for these scalar arguments.");
}
