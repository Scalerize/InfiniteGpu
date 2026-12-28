using InfiniteGPU.Compute.Operators;
using Xunit;
using Xunit.Abstractions;

namespace InfiniteGPU.RuntimeTests;

public sealed class BesselTests(ITestOutputHelper log)
{
    [Theory]
    [InlineData(OperationKind.BesselI0)]
    [InlineData(OperationKind.BesselI1)]
    [InlineData(OperationKind.ScaledBesselI0)]
    [InlineData(OperationKind.ScaledBesselI1)]
    public void ScaledAndUnscaledResultsMatchAnIndependentIntegral(OperationKind kind)
    {
        float[] x = [float.NegativeInfinity, -float.MaxValue, -1e20f, -100, -89, -88, -1e-8f, -0f, 0,
            1e-8f, MathF.BitDecrement(8), MathF.BitIncrement(8), 88, 89, 100, 1e20f, float.MaxValue,
            float.PositiveInfinity, float.NaN, .. Enumerable.Range(-1536, 3073).Select(i => i / 16f)];
        SpecialValueOracle.Verify(log, kind, x, Reference);
    }

    [Theory]
    [InlineData(OperationKind.BesselK0)]
    [InlineData(OperationKind.BesselK1)]
    [InlineData(OperationKind.ScaledBesselK0)]
    [InlineData(OperationKind.ScaledBesselK1)]
    public void SecondKindUsesItsSingularLimitAndPreservesTheScaledTail(OperationKind kind)
    {
        float[] x = [float.NegativeInfinity, -1, -1e-20f, -0f, 0, 1e-30f, 1e-20f, 1e-14f, 1e-9f,
            MathF.BitDecrement(1), MathF.BitIncrement(1), 1e20f, float.MaxValue, float.PositiveInfinity, float.NaN,
            .. Enumerable.Range(1, 1024).Select(i => i / 1024f), .. Enumerable.Range(1, 1536).Select(i => i / 16f)];
        SpecialValueOracle.Verify(log, kind, x, SecondKind);
    }

    // Integrate exp(-x cosh(t)) cosh(n t) directly. Choose the endpoint so
    // x (cosh(t)-1) = 96. Computing cosh(t)-1 as 2 sinh²(t/2) is stable for large x.
    private static double SecondKind(OperationKind kind, double x)
    {
        if (x < 0 || double.IsNaN(x)) return double.NaN;
        if (x == 0) return double.PositiveInfinity;
        if (double.IsInfinity(x)) return 0;
        bool first = kind is OperationKind.BesselK1 or OperationKind.ScaledBesselK1;
        bool scaled = kind is OperationKind.ScaledBesselK0 or OperationKind.ScaledBesselK1;
        const int steps = 512;
        double h = 2 * Math.Asinh(Math.Sqrt(48 / x)) / steps;
        double sum = 0;
        for (int i = 0; i <= steps; ++i)
        {
            double s = Math.Sinh(i * h * .5), y = 2 * s * s;
            double value = Math.Exp(-x * y) * (first ? 1 + y : 1);
            int weight = i == 0 || i == steps ? 1 : (i & 1) == 1 ? 4 : 2;
            sum += weight * value;
        }
        double result = sum * h / 3;
        return scaled ? result : result * Math.Exp(-x);
    }

    // Integrate exp(-2 |x| sin²(theta/2)) / pi over [0, pi]. Integration by
    // parts replaces cos(theta) with x sin²(theta) for I1, which remains
    // accurate at small x. Normalize the angle for the narrow peak at large x.
    private static double Reference(OperationKind kind, double x)
    {
        bool first = kind is OperationKind.BesselI1 or OperationKind.ScaledBesselI1;
        bool scaled = kind is OperationKind.ScaledBesselI0 or OperationKind.ScaledBesselI1;
        if (double.IsNaN(x)) return double.NaN;
        if (double.IsInfinity(x)) return scaled ? 0 : double.NaN;
        double z = Math.Abs(x), scale = Math.Sqrt(Math.Max(z, 1));
        const int steps = 512;
        double h = Math.Min(Math.PI, 16 / scale) / steps;
        double sum = 0;
        for (int i = 0; i <= steps; ++i)
        {
            double theta = i * h;
            double s = Math.Sin(theta * .5);
            double value = Math.Exp(-2 * z * s * s);
            if (first)
            {
                double sine = Math.Sin(theta);
                value *= x * sine * sine;
            }
            int weight = i == 0 || i == steps ? 1 : (i & 1) == 1 ? 4 : 2;
            sum += weight * value;
        }
        double result = sum * h / (3 * Math.PI);
        // The native ATen FP32 kernel forms exp(|x|) before applying the scale.
        return scaled ? result : result * (float)Math.Exp(z);
    }
}
