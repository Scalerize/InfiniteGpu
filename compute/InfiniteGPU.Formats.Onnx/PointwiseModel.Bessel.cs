using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Formats.Onnx;

internal static partial class PointwiseModel
{
    // I_n(x) = (x/2)^n sum_k (x*x/4)^k / (k! (k+n)!), for n = 0 or 1.
    // Use a normalized argument in [0,1] to keep all coefficients representable.
    internal static double BesselSeries(Span<double> terms, int n, double factor)
    {
        double total = terms[0] = 1;
        for (int i = 1; i < terms.Length; ++i)
        {
            terms[i] = terms[i - 1] * factor / (i * (i + n));
            total += terms[i];
        }
        return total;
    }

    // Interpolate sqrt(x) exp(x) K_n(x) at the eleven Chebyshev roots for u = 2/x - 1.
    // Substituting y = sqrt(2x) sinh(t/2) in the hyperbolic integral gives smooth values
    // at each root by integrating sqrt(2) exp(-y²) (1 + n y²/x) / sqrt(1 + y²/(2x)).
    private static ReadOnlySpan<double> KZeroTail =>
    [
        1.190157183, -.05227905778, .008067412245, -.001907490361, .0005687344573, -.0002021765897,
        .00007879363309, -.00002150399370, .000008496124791, -.00001529374917, .000007985118954
    ];

    private static ReadOnlySpan<double> KOneTail =>
    [
        1.461556974, .1879789619, -.01585288500, .003110917361, -.0008437940585, .0002818973015,
        -.0001054852009, .00002916964095, -.00001134509843, .00001872085304, -.000009648187095
    ];

    private static string[] Bessel(OperationKind kind, string x, Func<string, string[], string> emit,
        Func<float, string> scalar)
    {
        if (kind is OperationKind.BesselK0 or OperationKind.BesselK1 or OperationKind.ScaledBesselK0 or OperationKind.ScaledBesselK1)
            return SecondKind();
        bool scaled = kind is OperationKind.ScaledBesselI0 or OperationKind.ScaledBesselI1;
        int n = kind is OperationKind.BesselI1 or OperationKind.ScaledBesselI1 ? 1 : 0;
        string magnitude = emit("Abs", [x]);
        string t = emit("Mul", [emit("Mul", [x, x]), scalar(1f / 64f)]);
        Span<double> coefficients = stackalloc double[14];
        BesselSeries(coefficients, n, 16);
        string inner = Polynomial(t, coefficients);
        if (n == 1) inner = emit("Mul", [inner, emit("Mul", [x, scalar(.5f)])]);

        // For |x| > 8, expand exp(-|x|) sqrt(2 pi |x|) I_n(|x|) in 1/|x|.
        // Truncate before the terms begin increasing at the boundary.
        Span<double> tail = stackalloc double[11];
        tail[0] = 1;
        for (int i = 1; i < tail.Length; ++i)
        {
            int odd = 2 * i - 1;
            tail[i] = tail[i - 1] * (odd * odd - 4 * n * n) / (8 * i);
        }
        string p = Polynomial(emit("Reciprocal", [magnitude]), tail);
        string outer = emit("Div", [emit("Mul", [p, scalar(.3989422804014327f)]), emit("Sqrt", [magnitude])]);
        if (n == 1) outer = emit("Mul", [emit("Sign", [x]), outer]);
        if (scaled) inner = emit("Mul", [inner, emit("Exp", [emit("Neg", [magnitude])])]);
        else outer = emit("Mul", [emit("Exp", [magnitude]), outer]);
        return [emit("LessOrEqual", [magnitude, scalar(8)]), inner, outer];

        string[] SecondKind()
        {
            bool first = kind is OperationKind.BesselK1 or OperationKind.ScaledBesselK1;
            bool scale = kind is OperationKind.ScaledBesselK0 or OperationKind.ScaledBesselK1;
            // Around zero, separate the log(x) coefficient from the analytic series.
            // Differentiate K0 for x*K1 using K1 = -K0'. The harmonic term starts at ln(2)-gamma.
            Span<double> regular = stackalloc double[7];
            Span<double> logarithmic = stackalloc double[7];
            BesselSeries(logarithmic, 0, 1);
            double harmonic = .11593151565841245;
            for (int k = 0; k < regular.Length; ++k)
            {
                if (k > 0) harmonic += 1d / k;
                regular[k] = (first ? 1 - 2 * k * harmonic : harmonic) * logarithmic[k];
                logarithmic[k] *= first ? 2 * k : -1;
            }
            string square = emit("Mul", [emit("Mul", [x, x]), scalar(.25f)]);
            string value = emit("Add", [Polynomial(square, regular),
                emit("Mul", [Polynomial(square, logarithmic), emit("Log", [x])])]);
            if (first)
                value = emit("Where", [emit("Equal", [x, scalar(0)]),
                    emit("Reciprocal", [emit("Abs", [x])]), emit("Div", [value, x])]);
            string one = scalar(1);
            string u = emit("Sub", [emit("Div", [scalar(2), x]), one]);
            string far = emit("Div", [Polynomial(u, first ? KOneTail : KZeroTail), emit("Sqrt", [x])]);
            if (scale) value = emit("Mul", [value, emit("Exp", [x])]);
            else far = emit("Mul", [far, emit("Exp", [emit("Neg", [x])])]);
            return [emit("LessOrEqual", [x, one]), value, far];
        }

        string Polynomial(string argument, ReadOnlySpan<double> terms)
        {
            string value = scalar((float)terms[^1]);
            for (int i = terms.Length - 2; i >= 0; --i)
                value = emit("Add", [emit("Mul", [value, argument]), scalar((float)terms[i])]);
            return value;
        }
    }
}
