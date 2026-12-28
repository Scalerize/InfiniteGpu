using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Formats.Onnx;

internal static partial class PointwiseModel
{
    // For z >= 0, t = 1/(1+z) maps the entire positive half-line to (0, 1].
    // Approximate erfcx(z)/t at the 15 Chebyshev roots in u = 2t-1. The
    // function at each root is 2/sqrt(pi) times the integral over y >= 0
    // of exp(-(yt)^2 - 2y(1-t)). The CPU oracle verifies the interpolation
    // against independent quadrature, including the asymptote at t = 0.
    private static ReadOnlySpan<float> ScaledComplement =>
    [
        0.855167150f, 0.237680942f, -0.0955564603f, -0.0139102861f, 0.0253967512f,
        -0.00952915009f, -0.00123573164f, 0.00358268688f, -0.00228347722f, 0.000748790859f,
        0.000389422028f, -0.000850527722f, 0.000339556282f, 0.000182753007f, -0.000122425961f
    ];

    // Interpolate erf^-1(y)/y in y² for |y| <= 3/4. For smaller tail
    // probabilities d, interpolate erfc^-1(d)/r in 1/r, r = sqrt(-log d).
    // Chebyshev roots on [0,9/16] and [3/32,55/64] respectively, with
    // the ordinate computed by bisection of the defining integral. Thus
    // even the smallest positive FP32 d does not require the rounded 1-d.
    private static ReadOnlySpan<float> InverseCenter =>
    [
        .964021623f, .0934678242f, .0196911599f, .00517278770f, .00150964200f, .000469792052f,
        .000151840970f, .0000475819143f, .0000161047792f, .00000845060913f, .00000297498536f
    ];

    private static ReadOnlySpan<float> InverseTail =>
    [
        .844194889f, -.164949059f, -.00127610087f, .0132897440f, -.00530551793f, .00140037015f,
        -.000360741164f, .000160985684f, -.000203068354f, .000126811836f, .0000828224147f,
        -.0000591201133f, -.0000761541523f, .0000503530318f
    ];

    private static string[] InverseProbability(OperationKind kind, string x, Func<string, string[], string> emit,
        Func<float, string> scalar)
    {
        bool normal = kind == OperationKind.NormalQuantile;
        float scale = normal ? MathF.Sqrt(2) : 1;
        string one = scalar(1);
        string twice = normal ? emit("Add", [x, x]) : x;
        string y = normal ? emit("Sub", [twice, one]) : x;
        string magnitude = emit("Abs", [y]);
        string negative = emit("Less", [y, scalar(0)]);
        string u = emit("Sub", [emit("Mul", [emit("Mul", [y, y]), scalar(32f / 9)]), one]);
        string center = emit("Mul", [y, Polynomial(InverseCenter, u)]);

        string d = normal
            ? emit("Where", [negative, twice, emit("Sub", [one, y])])
            : emit("Sub", [one, magnitude]);
        string log = normal ? PositiveLog(d, emit, scalar) : emit("Log", [d]);
        string r = emit("Sqrt", [emit("Neg", [log])]);
        string v = emit("Sub", [emit("Mul", [emit("Reciprocal", [r]), scalar(128f / 49)]), scalar(61f / 49)]);
        string upper = emit("Mul", [r, Polynomial(InverseTail, v)]);
        string tail = emit("Where", [negative, emit("Neg", [upper]), upper]);
        return [emit("LessOrEqual", [magnitude, scalar(.75f)]), center, tail];

        string Polynomial(ReadOnlySpan<float> coefficients, string argument)
        {
            string value = scalar(scale * coefficients[^1]);
            for (int i = coefficients.Length - 2; i >= 0; --i)
                value = emit("Add", [emit("Mul", [value, argument]), scalar(scale * coefficients[i])]);
            return value;
        }
    }

    // The vector logarithm of some providers clamps positive subnormals to
    // the smallest normal. Bring small values into its normal range first.
    private static string PositiveLog(string value, Func<string, string[], string> emit, Func<float, string> scalar)
    {
        string shifted = emit("Mul", [value, scalar(MathF.ScaleB(1, 64))]);
        string tiny = emit("Sub", [emit("Log", [shifted]), scalar(64 * MathF.Log(2))]);
        return emit("Where", [emit("Less", [value, scalar(MathF.ScaleB(1, -32))]), tiny, emit("Log", [value])]);
    }

    private static string[] Probability(OperationKind kind, string x, Func<string, string[], string> emit,
        Func<float, string> scalar)
    {
        bool normal = kind is OperationKind.NormalCdf or OperationKind.LogNormalCdf;
        string negative = emit("Less", [x, scalar(0)]);
        string magnitude = emit("Abs", [x]);
        string one = scalar(1);
        string scale = scalar(normal ? .5f : 2);
        string z = normal ? emit("Mul", [magnitude, scalar(.7071067811865475f)]) : magnitude;
        string t = emit("Reciprocal", [emit("Add", [one, z])]);
        string u = emit("Sub", [emit("Add", [t, t]), one]);
        var coefficients = ScaledComplement;
        string p = scalar(coefficients[^1]);
        for (int i = coefficients.Length - 2; i >= 0; --i)
            p = emit("Add", [emit("Mul", [p, u]), scalar(coefficients[i])]);
        string scaled = emit("Mul", [t, p]);
        // Halve before squaring to avoid overflow of x*x for a representable x*x/2.
        string squared = emit("Mul", [x, normal ? emit("Mul", [scale, x]) : x]);
        if (kind == OperationKind.Erfcx)
        {
            string twice = emit("Mul", [scale, emit("Exp", [squared])]);
            return [negative, emit("Sub", [twice, scaled]), scaled];
        }

        string factor = normal ? emit("Mul", [scale, scaled]) : scaled;
        string tail = emit("Mul", [factor, emit("Exp", [emit("Neg", [squared])])]);
        if (kind == OperationKind.Erfc) return [negative, emit("Sub", [scale, tail]), tail];
        if (kind == OperationKind.NormalCdf) return [negative, tail, emit("Sub", [one, tail])];

        // Preserve the negative tail in log space even after exp(-x*x/2) underflows.
        string left = emit("Sub", [emit("Log", [factor]), squared]);
        string right = emit("Where", LogOnePlus(emit("Neg", [tail]), emit, scalar));
        return [negative, left, right];
    }
}
