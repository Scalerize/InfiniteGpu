using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static partial class ManagedArithmetic
{
    internal static float Evaluate(SpecialArithmetic operation, float x, float y = 0, float z = 0)
    {
        switch (operation.Kind)
        {
            case OperationKind.Atan2: return MathF.Atan2(x, y);
            case OperationKind.CopySign: return MathF.CopySign(x, y);
            case OperationKind.NextAfter:
                if (float.IsNaN(x) || float.IsNaN(y)) return x + y;
                return x == y ? y : x < y ? MathF.BitIncrement(x) : MathF.BitDecrement(x);
            case OperationKind.LogSigmoidGradient:
                float ratio = z / (1 + z);
                return x * (y < 0 ? 1 - ratio : ratio);
            case OperationKind.LogitGradient:
                if (operation.Epsilon < 0)
                {
                    if (y is < 0 or > 1) return float.NaN;
                }
                else if (y < operation.Epsilon || y > 1 - operation.Epsilon) return 0;
                return x / (y * (1 - y));
            case OperationKind.LogGamma: return (float)LogGamma(x);
            case OperationKind.GammaGradient: return GammaPath(x,y);
            case OperationKind.DirichletGradient: return DirichletPath(x,y,z);
            case OperationKind.Digamma: return (float)Digamma(x);
            case OperationKind.MvLogGamma:
                int p = operation.Order;
                if (x <= .5 * (p - 1)) throw new InvalidDataException("Multivariate gamma outside its domain.");
                double sum = .25 * p * (p - 1) * Math.Log(Math.PI);
                for (int i = 0; i < p; ++i) sum += LogGamma(x - .5 * i);
                return (float)sum;
            case OperationKind.PolyGamma:
                int n = operation.Order;
                if (n == 0) return (float)Digamma(x);
                if (x <= 0 && float.IsInteger(x))
                    return n == 1 || (n & 1) == 1 ? float.PositiveInfinity : float.NegativeInfinity;
                double gamma = (n & 1) == 1 ? 1 : -1;
                for (int i = 2; i <= n; ++i) gamma *= i;
                return (float)(gamma * HurwitzZeta(n + 1, x));
            case OperationKind.HurwitzZeta: return (float)HurwitzZeta(x, y);
            case OperationKind.GammaP:
            case OperationKind.GammaQ:
                return (float)RegularizedGamma(x, y, operation.Kind == OperationKind.GammaQ);
            case OperationKind.SphericalBesselJ0:
                return float.IsInfinity(x) ? 0 : x == 0 ? 1 : (float)(Math.Sin(x) / x);
            case OperationKind.BesselJ0:
            case OperationKind.BesselJ1:
            case OperationKind.BesselY0:
            case OperationKind.BesselY1:
                return (float)Cylindrical(operation.Kind, x);
            case OperationKind.AiryAi: return (float)Airy(x);
            default: throw Incompatible();
        }
    }

    private const double Euler = .5772156649015328606065;

    private static double LogGamma(double x) => ScalarMath.GammaFunction(x, logarithmic: true);

    // Recur to a positive argument, then use the asymptotic expansion through B12.
    // Implicit differentiation of a regularized lower gamma quantile.
    // For a small positive sample, differentiating the power series removes
    // both gamma factors and avoids forming a potentially underflowing PDF.
    private static float GammaPath(double concentration, double sample)
    {
        if (!(concentration >= .125 && concentration <= 32 && sample >= 0 && sample <= .75)) throw Incompatible();
        if (sample == 0) return 0;
        double term = 1, derivative = Digamma(concentration+1) - Math.Log(sample), value = derivative;
        for (int i = 1; i <= 24; ++i)
        {
            double inverse = 1 / (concentration+i);
            derivative += inverse;
            term *= sample * inverse;
            value += term * derivative;
            if (term < 1e-18) break;
        }
        return (float)(sample * value / concentration);
    }

    // The corresponding Dirichlet factor is the beta quantile derivative
    // divided by 1-x. Differentiate the integrated binomial expansion on
    // the small-x branch, keeping beta = total - alpha constant.
    private static float DirichletPath(double sample, double concentration, double total)
    {
        double other = total - concentration;
        if (!(concentration >= .125 && concentration <= 16 && other >= .125 && other <= 8 &&
            sample >= 0 && sample <= .25 && sample * total <= 1)) throw Incompatible();
        if (sample == 0) return 0;
        double offset = Digamma(concentration) - Digamma(total) - Math.Log(sample);
        double term = 1, derivative = 0;
        for (int i = 0; i <= 32; ++i)
        {
            double inverse = 1 / (concentration+i);
            derivative += term * inverse * (offset + inverse);
            term *= sample * (1 - other / (i+1));
            if (Math.Abs(term) < 1e-18) break;
        }
        return (float)(sample * derivative / Math.Pow(1 - sample,other));
    }

    private static double Digamma(double x)
    {
        if (x == 0) return -1.0 / x;
        if (x < 0)
        {
            if (double.IsInteger(x)) return double.NaN;
            return Digamma(1 - x) - Math.PI / double.TanPi(x);
        }
        double offset = 0;
        while (x < 12)
        {
            offset -= 1 / x;
            x++;
        }
        double u = 1 / (x * x);
        return offset + Math.Log(x) - .5 / x - u * (1.0 / 12 - u * (1.0 / 120 - u *
            (1.0 / 252 - u * (1.0 / 240 - u * (1.0 / 132 - u * 691.0 / 32760)))));
    }

    private static double HurwitzZeta(double s, double q)
    {
        if (s == 1) return double.PositiveInfinity;
        if (!(s > 1) || double.IsNaN(q)) return double.NaN;
        if (q <= 0)
        {
            if (double.IsInteger(q)) return double.PositiveInfinity;
            if (!double.IsInteger(s) || double.IsInfinity(q)) return double.NaN;
            // Shift a negative, non-integral origin without summing a potentially
            // unbounded number of terms. The two positive tails cancel exactly.
            double shift = Math.Floor(q);
            double f = q - shift;
            double negative = HurwitzZeta(s, 1 - f) - HurwitzZeta(s, 1 - q);
            return HurwitzZeta(s, f) + (double.IsEvenInteger(s) ? negative : -negative);
        }
        if (double.IsPositiveInfinity(q)) return 0;
        if (double.IsPositiveInfinity(s)) return Math.Pow(q, -s);

        // Euler-Maclaurin tail. B(2k)/(2k)! for k = 1..8.
        ReadOnlySpan<double> factors = [1.0 / 12, -1.0 / 720, 1.0 / 30240, -1.0 / 1209600,
            1.0 / 47900160, -691.0 / 1307674368000, 1.0 / 74724249600, -3617.0 / 10670622842880000];
        double sum = 0;
        for (int i = 0; i < 16; ++i, q++)
        {
            double term = Math.Pow(q, -s);
            if (term <= sum * 1e-16 || double.IsPositiveInfinity(term)) return sum + term;
            sum += term;
        }
        double edge = Math.Pow(q, -s);
        if (edge == 0) return sum;
        sum += edge * (.5 + q / (s - 1));
        double derivative = s * edge / q;
        for (int k = 0; k < factors.Length; ++k)
        {
            sum += factors[k] * derivative;
            derivative *= (s + 2 * k + 1) * (s + 2 * k + 2) / (q * q);
        }
        return sum;
    }

    private static double RegularizedGamma(double a, double x, bool complement)
    {
        if (double.IsNaN(a) || double.IsNaN(x) || a < 0 || x < 0 ||
            a == 0 && x == 0 || double.IsInfinity(a) && double.IsInfinity(x)) return double.NaN;
        if (a == 0 || double.IsInfinity(x)) return complement ? 0 : 1;
        if (x == 0 || double.IsInfinity(a)) return complement ? 1 : 0;
        if (a > 1e5)
        {
            // The standardized gamma distribution is close to the normal law
            // here. Correct for skewness and excess kurtosis through O(1/a).
            double z = (x - a) / Math.Sqrt(a);
            if (Math.Abs(z) > 40) return z < 0 == complement ? 1 : 0;
            double square = z * z;
            double correction = Math.Exp(-.5 * square) / Math.Sqrt(2 * Math.PI) *
                ((1 - square) / (3 * Math.Sqrt(a)) - z * (2 * square * square - 11 * square + 3) / (36 * a));
            double normal = .5 * ScalarMath.ErrorFunction((complement ? z : -z) / Math.Sqrt(2), complement: true);
            return Math.Clamp(complement ? normal - correction : normal + correction, 0, 1);
        }

        double logScale = a * Math.Log(x) - x - LogGamma(a);
        double value;
        if (x < a + 1)
        {
            double term = 1, sum = 1;
            for (int i = 1; i <= 4096; ++i)
            {
                term *= x / (a + i);
                sum += term;
                if (term < 1e-16 * sum) break;
            }
            double logLower = logScale - Math.Log(a) + Math.Log(sum);
            value = complement ? -double.ExpM1(logLower) : Math.Exp(logLower);
        }
        else
        {
            // Continued fraction for the upper tail, evaluated by Lentz's recurrence.
            const double small = 1e-250;
            double b = x + 1 - a, c = 1 / small, d = 1 / b, fraction = d;
            for (int i = 1; i <= 4096; ++i)
            {
                double coefficient = i * (a - i);
                b += 2;
                d = coefficient * d + b;
                c = b + coefficient / c;
                if (Math.Abs(d) < small) d = small;
                if (Math.Abs(c) < small) c = small;
                d = 1 / d;
                double delta = d * c;
                fraction *= delta;
                if (Math.Abs(delta - 1) < 1e-15) break;
            }
            double upper = Math.Exp(logScale) * fraction;
            value = complement ? upper : 1 - upper;
        }
        return Math.Clamp(value, 0, 1);
    }
}
