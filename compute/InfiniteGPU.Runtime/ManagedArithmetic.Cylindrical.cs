using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static partial class ManagedArithmetic
{
    private static double Cylindrical(OperationKind kind, double x)
    {
        bool second = kind is OperationKind.BesselY0 or OperationKind.BesselY1;
        bool odd = kind is OperationKind.BesselJ1 or OperationKind.BesselY1;
        if (second && x < 0 || !double.IsFinite(x)) return double.NaN;
        if (x == 0) return second ? double.NegativeInfinity : odd ? x : 1;
        double a = Math.Abs(x), answer;
        if (a < 12)
        {
            // Differentiate the power series for J0 and Y0 to obtain order one.
            double term = 1, j0 = 1, j1 = 0, harmonic = 0, h0 = 0, h1 = 0;
            for (int k = 1; k <= 64; ++k)
            {
                term *= -.25 * a * a / (k * k);
                j0 += term;
                j1 -= k * term;
                harmonic += 1.0 / k;
                h0 += harmonic * term;
                h1 += harmonic * k * term;
                if (Math.Abs(term) < 1e-20) break;
            }
            j1 *= 2 / a;
            if (second)
            {
                double offset = Math.Log(a * .5) + Euler;
                answer = 2 / Math.PI * (odd ? offset * j1 + (2 * h1 - j0) / a : offset * j0 - h0);
            }
            else answer = odd ? j1 : j0;
        }
        else
        {
            // Hankel expansion, truncated before the first growing term.
            double p = 1, q = 0, term = 1;
            for (int k = 1; k <= 32; ++k)
            {
                int i = 2 * k - 1;
                double next = term * ((odd ? 4 : 0) - i * i) / (8 * k * a);
                if (Math.Abs(next) > Math.Abs(term)) break;
                term = next;
                if ((k & 1) == 0) p += (k & 2) == 0 ? term : -term;
                else q += (k & 2) == 0 ? term : -term;
                if (Math.Abs(term) < 1e-17) break;
            }
            var (sin, cos) = Math.SinCos(a);
            double c = odd ? sin - cos : sin + cos;
            double s = odd ? -sin - cos : sin - cos;
            answer = (second ? s * p + c * q : c * p - s * q) / Math.Sqrt(Math.PI * a);
        }
        return odd && x < 0 ? -answer : answer;
    }

    private static double Airy(double x)
    {
        if (!double.IsFinite(x)) return double.NaN;
        if (x > 32) return 0;
        if (Math.Abs(x) < 6)
        {
            // y'' = x y. The only two nonzero Taylor series have degrees
            // divisible by three and congruent to one modulo three.
            const double initial = .3550280538878172392601;
            const double slope = -.2588194037928067984052;
            double a = initial, b = slope * x, cube = x * x * x, result = a + b;
            for (int k = 3; k <= 150; k += 3)
            {
                a *= cube / (k * (k - 1));
                b *= cube / (k * (k + 1));
                result += a + b;
                if (Math.Abs(a) + Math.Abs(b) < 1e-20) break;
            }
            return result;
        }

        double radius = Math.Abs(x);
        double z = 2 * radius * Math.Sqrt(radius) / 3;
        double even = 1, odd = 0, term = 1;
        for (int k = 1; k <= 32; ++k)
        {
            double next = term * (6 * k - 1) * (6 * k - 5) / (72 * k * z);
            if (next > term) break;
            term = next;
            double signed = x < 0 && (k & 2) != 0 ? -term : term;
            if ((k & 1) == 0) even += signed;
            else odd += signed;
            if (term < 1e-17) break;
        }
        double scale = 1 / Math.Sqrt(Math.PI * Math.Sqrt(radius));
        if (x > 0) return .5 * scale * Math.Exp(-z) * (even - odd);
        var (s, c) = Math.SinCos(z + Math.PI / 4);
        return scale * (s * even - c * odd);
    }
}
