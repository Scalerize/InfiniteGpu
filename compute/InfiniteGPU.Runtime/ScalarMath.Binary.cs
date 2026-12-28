using InfiniteGPU.Compute.Operators;
using C = System.Numerics.Complex;
using static InfiniteGPU.Compute.Operators.ScalarFunction;
using V = InfiniteGPU.Compute.Operators.ScalarValue;

namespace InfiniteGPU.Runtime;

public static partial class ScalarMath
{
    private static ScalarResult Binary(ScalarFunction f, V a, V b)
    {
        if (f == Complex) return new(new V(new C(a.Real, b.Real)));
        if (f == Polar) return new(new V(C.FromPolarCoordinates(a.Real, b.Real)));
        if (a.Type == ScalarType.Bool && b.Type == ScalarType.Bool) return new(new V(f switch
        {
            And => a.Boolean && b.Boolean, Or => a.Boolean || b.Boolean,
            NotEqual or Xor => a.Boolean != b.Boolean, Equal => a.Boolean == b.Boolean,
            _ => throw Invalid()
        }));
        if (a.Type == ScalarType.Int64 && b.Type == ScalarType.Int64)
        {
            long l = a.Integer, r = b.Integer;
            if (f is Equal or NotEqual or Less or LessOrEqual or Greater or GreaterOrEqual)
                return new(new V(Compare(f, l, r)));
            if (f is Add or Subtract or Multiply or And or Or or Xor or LeftShift or RightShift
                or IntegerPower or Gcd or TruncateDivision)
                return new(new V(Discrete(f, l, r)));
            if (f is FloorDivide or Remainder or DivideRemainder)
            {
                if (r == 0) throw Invalid();
                var (quotient, rem) = Math.DivRem(l, r);
                if (rem != 0 && (rem < 0) != (r < 0))
                {
                    quotient--;
                    rem += r;
                }
                return Division(f, new V(quotient), new V(rem));
            }
        }
        if (a.Type == ScalarType.Complex128 || b.Type == ScalarType.Complex128)
        {
            var l = a.Number;
            var r = b.Number;
            if (f is Equal or NotEqual) return new(new V(f == Equal ? l == r : l != r));
            return new(new V(f switch
            {
                Add => l + r, Subtract => l - r, Multiply => l * r,
                Divide when r != C.Zero => l / r, Power => C.Pow(l, r),
                LogBase when r != C.One => C.Log(l) / C.Log(r),
                _ => throw Invalid()
            }));
        }
        double x = a.Real, y = b.Real;
        if (f is Equal or NotEqual or Less or LessOrEqual or Greater or GreaterOrEqual)
            return new(new V(Compare(f, x, y)));
        if (f is FloorDivide or Remainder or DivideRemainder)
        {
            if (y == 0) throw Invalid();
            if (f == Remainder)
                return new(new V((y + x % y) % y));
            double remainder = x % y;
            if (remainder != 0 && (remainder < 0) != (y < 0)) remainder += y;
            if (remainder == 0) remainder = Math.CopySign(0, y);
            return Division(f, new V(Math.Floor(x / y)), new V(remainder));
        }
        return new(new V(f switch
        {
            Add => x + y, Subtract => x - y, Multiply => x * y,
            Divide when y != 0 => x / y, Modulus when y != 0 => x % y, Power => Math.Pow(x, y),
            Scale => Math.ScaleB(x, checked((int)b.Integer)), Atan2 => Math.Atan2(x, y),
            IeeeRemainder when y != 0 => Math.IEEERemainder(x, y),
            LogBase when y != 1 => Math.Log(x) / Math.Log(y),
            CopySign => Math.CopySign(x, y), _ => throw Invalid()
        }));
    }

    private static bool Compare<T>(ScalarFunction function, T a, T b)
        where T : System.Numerics.IComparisonOperators<T, T, bool> => function switch
    {
        Equal => a == b, NotEqual => a != b, Less => a < b, LessOrEqual => a <= b,
        Greater => a > b, GreaterOrEqual => a >= b, _ => throw Invalid()
    };

    private static ScalarResult Division(ScalarFunction f, V quotient, V remainder) => f switch
    {
        FloorDivide => new(quotient), Remainder => new(remainder),
        DivideRemainder => new(quotient, remainder), _ => throw Invalid()
    };

    private static long Discrete(ScalarFunction f, long x, long y)
    {
        checked
        {
            switch (f)
            {
                case Add: return x + y;
                case Subtract: return x - y;
                case Multiply: return x * y;
                case And: return x & y;
                case Or: return x | y;
                case Xor: return x ^ y;
                case LeftShift when y is >= 0 and < 64: return (long)((Int128)x << (int)y);
                case RightShift when y is >= 0 and < 64: return x >> (int)y;
                case TruncateDivision when y != 0: return x / y;
                case Gcd:
                    Int128 u = Int128.Abs(x), v = Int128.Abs(y);
                    while (v != 0) (u, v) = (v, u % v);
                    return (long)u;
                case IntegerPower when y >= 0:
                    long answer = 1;
                    while (y != 0)
                    {
                        if ((y & 1) != 0) answer *= x;
                        y >>= 1;
                        if (y != 0) x *= x;
                    }
                    return answer;
                default: throw Invalid();
            }
        }
    }

    private static long FactorialOf(long value)
    {
        if (value is < 0 or > 20) throw Invalid();
        long result = 1;
        for (long i = 2; i <= value; ++i) result *= i;
        return result;
    }

    private static long Length(long start, long stop, long step)
    {
        if (step == 0) throw Invalid();
        Int128 distance = step < 0 ? (Int128)start - stop : (Int128)stop - start;
        return distance <= 0 ? 0 : checked((long)((distance - 1) / Int128.Abs(step) + 1));
    }
}
