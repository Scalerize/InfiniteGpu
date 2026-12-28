namespace InfiniteGPU.Runtime;

public static partial class ScalarMath
{
    // DLMF 7.6.2 and 7.9.1. Use the positive-term series near zero, and evaluate
    // the complementary tail directly so 1 - erf(x) never destroys a small erfc(x).
    internal static double ErrorFunction(double value, bool complement = false)
    {
        if (double.IsNaN(value)) return double.NaN;
        double x = Math.Abs(value);
        double erf, erfc;
        if (x < 1.25)
        {
            double term = x, sum = x;
            for (int n = 1; n <= 48; ++n)
            {
                term *= 2 * x * x / (2 * n + 1);
                double previous = sum;
                sum += term;
                if (previous == sum) break;
            }
            erf = 2 * Math.Exp(-x * x) * sum / Math.Sqrt(Math.PI);
            erfc = 1 - erf;
        }
        else
        {
            double denominator = x;
            if (x <= 28)
                for (int n = 192; n > 0; --n)
                    denominator = x + (n * .5) / denominator;
            erfc = Math.Exp(-x * x) / (Math.Sqrt(Math.PI) * denominator);
            erf = 1 - erfc;
        }
        return complement ? value < 0 ? 2 - erfc : erfc : Math.CopySign(erf, value);
    }

    // DLMF 5.5.1, 5.5.3 and 5.11.1. Keep the product of the recurrence in
    // logarithmic form. The expansion begins at x >= 10, including reflected inputs.
    internal static double GammaFunction(double x, bool logarithmic)
    {
        if (double.IsNaN(x)) return double.NaN;
        if (double.IsPositiveInfinity(x)) return x;
        if (x == 0) return logarithmic ? double.PositiveInfinity : Math.CopySign(double.PositiveInfinity, x);
        if (x < 0 && (double.IsInfinity(x) || double.IsInteger(x)))
            return logarithmic ? double.PositiveInfinity : double.NaN;
        if (x is > 0 and <= 21 && double.IsInteger(x))
        {
            long factorial = FactorialOf((long)x - 1);
            return logarithmic ? Math.Log(factorial) : factorial;
        }

        double sign = 1;
        double log;
        if (x >= .5) log = PositiveLogGamma(x);
        else if (Math.Abs(x) < 1e-16)
        {
            // Multiplying a subnormal by pi would lose leading digits in the reflection.
            sign = x;
            log = -Math.Log(Math.Abs(x));
        }
        else
        {
            sign = double.SinPi(x);
            log = Math.Log(Math.PI) - Math.Log(Math.Abs(sign)) - PositiveLogGamma(1 - x);
        }
        return logarithmic ? log : Math.CopySign(Math.Exp(log), sign);
    }

    private static double PositiveLogGamma(double x)
    {
        double shift = 0;
        while (x < 10)
        {
            shift += Math.Log(x);
            x += 1;
        }
        double t = 1 / (x * x);
        double series = -3617d / 122400;
        series = 1d / 156 + t * series;
        series = -691d / 360360 + t * series;
        series = 1d / 1188 + t * series;
        series = -1d / 1680 + t * series;
        series = 1d / 1260 + t * series;
        series = -1d / 360 + t * series;
        series = 1d / 12 + t * series;
        return (x - .5) * Math.Log(x) - x + Math.Log(2 * Math.PI) * .5 + series / x - shift;
    }
}
