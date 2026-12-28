using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

/// <summary>Conservative unfused cost of a pointwise composition. Each intermediate
/// is bounded by the broadcast output. The public output is already charged separately.</summary>
internal readonly record struct PointwiseCost(int Floats, int Masks, int Constants)
{
    internal int Operations => Floats + Masks + 1;
    internal long WorkspaceBytes(int outputBytes) =>
        (long)Floats * outputBytes + (long)Masks * (outputBytes / sizeof(float)) + Constants * sizeof(float);

    internal static PointwiseCost Of(PortableOperation op) => op.Kind switch
    {
        // Include the largest unfused graph, even when the CPU can use one native instruction.
        OperationKind.BartlettWindow => new(4, 0, 5),
        OperationKind.HannWindow or OperationKind.HammingWindow => new(4, 0, 6),
        OperationKind.BlackmanWindow => new(8, 0, 7),
        OperationKind.MelWeightMatrix when op is MelFilterBank bank => new(8, 0, 7 + 4 * bank.Bands),
        OperationKind.KaiserWindow => new(5 + 2 * SignalWindow.KaiserOrder, 0, 7 + SignalWindow.KaiserOrder),
        OperationKind.Asin => new(5, 1, 1),
        OperationKind.Atan => new(1, 1, 0),
        OperationKind.Asinh => new(6, 2, 3),
        OperationKind.AddRelu => new(2, 2, 2),
        OperationKind.TensorClamp => new(11, 8, 1),
        OperationKind.Threshold when op is ValueThreshold threshold => new(1 + SignSteps(threshold.Value), 1, 2),
        OperationKind.ReplaceNonFinite when op is NonFiniteReplacement fill =>
            new(3 + SignSteps(fill.NaN) + SignSteps(fill.PositiveInfinity) + SignSteps(fill.NegativeInfinity), 3, 3),
        OperationKind.ThresholdGradient => new(0, 1, 2),
        OperationKind.LeakyReluGradient or OperationKind.RReluGradient or OperationKind.ShrinkGradient => new(1, 1, 2),
        OperationKind.HardTanhGradient => new(0, 3, 3),
        OperationKind.HardSigmoidGradient => new(1, 3, 4),
        OperationKind.HardSwishGradient => new(4, 2, 4),
        OperationKind.SigmoidGradient or OperationKind.TanhGradient => new(2, 0, 1),
        OperationKind.SwishGradient => new(5, 0, 2),
        OperationKind.SoftplusGradient => new(5, 1, 3),
        OperationKind.MishGradient => new(8, 0, 1),
        OperationKind.EluGradient => new(3, 1, 2),
        OperationKind.EluResultGradient => new(2, 1, 2),
        OperationKind.GeluGradient => new(10, 0, 5),
        OperationKind.TanhGeluGradient => new(17, 0, 7),
        OperationKind.OrthogonalPolynomial => Polynomial((OrthogonalPolynomial)op),
        OperationKind.Rsqrt => new(1, 0, 0),
        OperationKind.Log2 or OperationKind.Log10 => new(1, 0, 1),
        OperationKind.Trunc => new(2, 1, 1),
        OperationKind.Frac => new(3, 1, 1),
        // The extra Gather produces one scalar, bounded by the broadcast output. The index is Int64.
        OperationKind.AddCMul or OperationKind.AddCDiv when op is ScaledAddition { ScaleCount: > 0 } => new(3, 0, 2),
        OperationKind.AddCMul or OperationKind.AddCDiv => new(2, 0, 1),
        OperationKind.Lerp => new(7, 1, 2),
        OperationKind.Deg2Rad or OperationKind.Rad2Deg => new(0, 0, 1),
        OperationKind.LogSigmoid or OperationKind.LogSigmoidBuffer => new(2, 0, 0),
        OperationKind.PReluGradient or OperationKind.PReluSlopeGradient => new(1, 1, 1),
        OperationKind.Sinc => new(3, 1, 3),
        OperationKind.Logit => op is LogOdds { Epsilon: not null } ? new(3, 0, 3) : new(2, 0, 1),
        OperationKind.BesselK0 => new(56, 1, 28),
        OperationKind.BesselK1 => new(60, 2, 29),
        OperationKind.ScaledBesselK0 => new(55, 1, 28),
        OperationKind.ScaledBesselK1 => new(59, 2, 29),
        OperationKind.BesselI0 => new(55, 1, 28),
        OperationKind.BesselI1 => new(59, 1, 29),
        OperationKind.ScaledBesselI0 => new(56, 1, 28),
        OperationKind.ScaledBesselI1 => new(60, 1, 29),
        OperationKind.InverseErf => new(61, 2, 31),
        OperationKind.NormalQuantile => new(68, 3, 34),
        OperationKind.Entropy => new(8, 3, 5),
        OperationKind.Erfc => new(39, 1, 18),
        OperationKind.Erfcx => new(38, 1, 18),
        OperationKind.NormalCdf => new(42, 1, 19),
        OperationKind.LogNormalCdf => new(51, 3, 20),
        OperationKind.Log1P => new(6, 2, 1),
        OperationKind.ExpM1 => new(7, 2, 2),
        OperationKind.XLogY => new(3, 2, 1),
        OperationKind.XLog1PY => new(9, 4, 2),
        OperationKind.NumericMask => new(0, op is NumericMask { Predicate: OperationKind.NotEqual } ? 2 : 1, 0),
        OperationKind.LogAddExp => new(13, 3, 2),
        OperationKind.LogAddExp2 => new(15, 3, 3),
        OperationKind.Hypot => new(12, 4, 2),
        OperationKind.Heaviside => new(1, 3, 2),
        OperationKind.FMin => new(5, 10, 1),
        OperationKind.FMax => new(6, 10, 1),
        OperationKind.Remainder => new(2, 6, 1),
        OperationKind.FloorDivide => new(12, 9, 3),
        OperationKind.TruncateDivide => new(3, 1, 1),
        _ => default
    };

    private static int SignSteps(float value) => float.IsNegative(value) && value == 0 ? 2 : 0;

    private static PointwiseCost Polynomial(OrthogonalPolynomial polynomial)
    {
        int degree = polynomial.Degree ?? OrthogonalPolynomial.MaximumDegree;
        if (degree == 0) return new(0, 0, 1);
        var basis = polynomial.Basis;
        bool twice = basis is PolynomialFamily.ChebyshevU or PolynomialFamily.ChebyshevV or PolynomialFamily.ChebyshevW
            or PolynomialFamily.HermiteH || degree > 1 && basis == PolynomialFamily.ChebyshevT;
        bool offset = basis is PolynomialFamily.ChebyshevV or PolynomialFamily.ChebyshevW or PolynomialFamily.Laguerre;
        int transforms = (polynomial.Shifted ? 2 : 0) + (twice ? 1 : 0);
        int constants = (polynomial.Shifted ? 1 : 0) + (twice ? 1 : 0) +
            (degree > 1 || offset || polynomial.Shifted ? 1 : 0);
        (int terms, int coefficients) = basis switch
        {
            PolynomialFamily.Legendre or PolynomialFamily.Laguerre => (5, 3),
            PolynomialFamily.HermiteH or PolynomialFamily.HermiteHe => (3, 1),
            _ => (2, 0)
        };
        int choices = polynomial.Degree.HasValue ? 0 : degree;
        int outputs = transforms + (offset ? 1 : 0) + (degree - 1) * terms;
        return new(outputs + choices, choices, constants + (degree - 1) * coefficients + choices);
    }
}
