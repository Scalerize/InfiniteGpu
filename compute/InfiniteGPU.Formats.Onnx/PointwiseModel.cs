using InfiniteGPU.Compute.Operators;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

/// <summary>Pointwise FP32 compositions at opset 18. The public output belongs to the final node.
/// The corresponding worst-case temporary storage is included in TensorRegion.</summary>
internal static partial class PointwiseModel
{
    internal static string[] LogOnePlus(string value, Func<string, string[], string> emit, Func<float, string> scalar)
    {
        // Correct for the rounding of 1+x. Two guards preserve tiny x and positive infinity.
        string one = scalar(1);
        string sum = emit("Add", [one, value]);
        string logarithm = emit("Log", [sum]);
        string ratio = emit("Div", [value, emit("Sub", [sum, one])]);
        string adjusted = emit("Where", [emit("Equal", [sum, value]), logarithm, emit("Mul", [logarithm, ratio])]);
        return [emit("Equal", [sum, one]), value, adjusted];
    }

    internal static void Lower(GraphProto graph, NodeProto node, PortableOperation operation,
        Func<string, string>? newNode = null, Func<string, string>? newValue = null)
    {
        int serial = 0;
        var inputs = node.Input.ToArray();
        string x = inputs[0];
        node.Input.Clear();
        switch (operation.Kind)
        {
            case OperationKind.Asin:
            {
                // Some shader approximations have an absolute bias near zero.
                // Apply the sine residual once. Its gain is bounded even at ±1.
                string estimate = Emit("Asin", x);
                string residual = Emit("Sub", x, Emit("Sin", estimate));
                string refinedAngle = Emit("Add", estimate, residual);
                // asin(x) rounds to x in this interval, including signed zero.
                Finish("Where", Emit("Less", Emit("Abs", x), Scalar(1f / 4096f)), x, refinedAngle);
                break;
            }
            case OperationKind.Atan:
                // Some drivers return a finite angle for a NaN input.
                Finish("Where", Emit("IsNaN", x), x, Emit("Atan", x));
                break;
            case OperationKind.Asinh:
            {
                // Evaluating on the positive half-line avoids cancellation for large
                // negative arguments. Above 2^16, log(2|x|) is accurate to better
                // than one FP32 ulp and avoids overflow in the native square.
                string magnitude = Emit("Abs", x);
                string large = Emit("Greater", magnitude, Scalar(65536));
                string limit = Emit("Add", Emit("Log", magnitude), Scalar(MathF.Log(2)));
                string hyperbolic = Emit("Where", large, limit, Emit("Asinh", magnitude));
                Finish("Where", Emit("Less", x, Scalar(0)), Emit("Neg", hyperbolic), hyperbolic);
                break;
            }
            case OperationKind.AddRelu:
            {
                // ATen's fused FP32 kernel saturates positive overflow. A
                // provider Relu can also return -0 for strictly negative sums.
                string sum = Emit("Add", x, inputs[1]), low = Scalar(0), high = Scalar(float.MaxValue);
                var positivePart = Emit("Where", Emit("Less", sum, low), low, sum);
                Finish("Where", Emit("Greater", sum, high), high, positivePart);
                break;
            }
            case OperationKind.Threshold:
            {
                var threshold = (ValueThreshold)operation;
                string cut = Emit("LessOrEqual", x, Scalar(threshold.Limit));
                Finish("Identity", Replace(x, cut, threshold.Value));
                break;
            }
            case OperationKind.ReplaceNonFinite:
            {
                var fill = (NonFiniteReplacement)operation;
                var value = Replace(x, Emit("IsNaN", x), fill.NaN);
                var positiveMask = Emit("IsInf", x);
                graph.Node[^1].Attribute.Add(new AttributeProto
                    { Name = "detect_negative", Type = AttributeProto.Types.AttributeType.Int, I = 0 });
                value = Replace(value, positiveMask, fill.PositiveInfinity);
                var negativeMask = Emit("IsInf", x);
                graph.Node[^1].Attribute.Add(new AttributeProto
                    { Name = "detect_positive", Type = AttributeProto.Types.AttributeType.Int, I = 0 });
                Finish("Identity", Replace(value, negativeMask, fill.NegativeInfinity));
                break;
            }
            case OperationKind.TensorClamp:
            {
                // Clamp in order, even when upper < lower. ONNX Min/Max can
                // discard a NaN bound. Preserve the selected lane's zero sign.
                string origin = Scalar(0);
                string[] lower = SelectBound(x, inputs[1], "Less");
                Finish("Sub", SelectBound(Emit("Sub", lower), inputs[2], "Greater"));
                break;

                string[] SelectBound(string data, string bound, string predicate)
                {
                    var choose = Emit("Or", Emit(predicate, data, bound), Emit("IsNaN", bound));
                    var selected = Emit("Neg", Emit("Where", Emit("Not", choose), origin, Emit("Neg", bound)));
                    return [selected, Emit("Where", choose, origin, Emit("Neg", data))];
                }
            }
            case OperationKind.RReluGradient when operation is ActivationGradient { UsesNoise: true }:
                Finish("Mul", inputs[2], x);
                break;
            case OperationKind.RReluGradient:
            case >= OperationKind.ThresholdGradient and <= OperationKind.TanhGeluGradient:
                ActivationGradientModel.Lower((ActivationGradient)operation, x, inputs[1], Emit, Scalar,
                    (name, args) =>
                    {
                        Finish(name, args);
                        return node.Output[0];
                    });
                break;
            case OperationKind.OrthogonalPolynomial:
                Polynomial((OrthogonalPolynomial)operation);
                break;
            case OperationKind.Rsqrt:
                Finish("Reciprocal", Emit("Sqrt", x));
                break;
            case OperationKind.Log2 or OperationKind.Log10:
                Finish("Div", Emit("Log", x), Scalar(MathF.Log(operation.Kind == OperationKind.Log2 ? 2 : 10)));
                break;
            case OperationKind.Trunc or OperationKind.Frac or OperationKind.TruncateDivide:
                if (operation.Kind == OperationKind.TruncateDivide) x = Emit("Div", x, inputs[1]);
                string positive = Emit("Greater", x, Scalar(0));
                string up = Emit("Ceil", x);
                string down = Emit("Floor", x);
                if (operation.Kind != OperationKind.Frac) Finish("Where", positive, down, up);
                else Finish("Sub", x, Emit("Where", positive, down, up));
                break;
            case OperationKind.Remainder or OperationKind.FloorDivide:
            {
                // fmod follows the dividend. Remainder and the associated floor quotient
                // require the divisor's sign unless the remainder is already exactly zero.
                string divisor = inputs[1], origin = Scalar(0);
                string residual = Emit("Mod", x, divisor);
                graph.Node[^1].Attribute.Add(new AttributeProto
                    { Name = "fmod", Type = AttributeProto.Types.AttributeType.Int, I = 1 });
                string same = Emit("Equal", Emit("Less", residual, origin), Emit("Less", divisor, origin));
                string unchanged = Emit("Or", same, Emit("Equal", residual, origin));
                if (operation.Kind == OperationKind.Remainder)
                {
                    Finish("Where", Emit("Not", unchanged), Emit("Add", residual, divisor), residual);
                    break;
                }
                // Quotient rounding alone loses exact multiples near a representable
                // boundary. Recover the integral part, correct its sign and snap within a
                // half unit. For a zero divisor preserve IEEE division, including infinity.
                string unit = Scalar(1);
                string ieee = Emit("Div", x, divisor);
                string whole = Emit("Div", Emit("Sub", x, residual), divisor);
                whole = Emit("Where", unchanged, whole, Emit("Sub", whole, unit));
                string below = Emit("Floor", whole);
                string upOne = Emit("Greater", Emit("Sub", whole, below), Scalar(.5f));
                string rounded = Emit("Where", upOne, Emit("Add", below, unit), below);
                string signed = Emit("Where", Emit("Not", Emit("Equal", whole, origin)), rounded, Emit("Mul", ieee, origin));
                Finish("Where", Emit("Equal", divisor, origin), ieee, signed);
                break;
            }
            case OperationKind.AddCMul or OperationKind.AddCDiv:
                var addition = (ScaledAddition)operation;
                string coefficient;
                if (addition.ScaleCount == 0) coefficient = Scalar(addition.Scale);
                else
                {
                    string index = newValue?.Invoke("index") ?? $"{node.Name}_i{serial++}";
                    graph.Initializer.Add(new TensorProto { Name = index, DataType = (int)ScalarType.Int64,
                        Int64Data = { addition.ScaleSlot } });
                    coefficient = Emit("Gather", inputs[3], index);
                }
                string scaled = Emit("Mul", inputs[1], coefficient);
                Finish("Add", x, Emit(operation.Kind == OperationKind.AddCMul ? "Mul" : "Div", scaled, inputs[2]));
                break;
            case OperationKind.Lerp:
            {
                // ATen changes the reference endpoint near one to limit cancellation.
                string b = inputs[1], c = inputs[2];
                string delta = Emit("Sub", b, x);
                string small = Emit("Less", Emit("Abs", c), Scalar(.5f));
                string left = Emit("Add", x, Emit("Mul", c, delta));
                string right = Emit("Sub", b, Emit("Mul", Emit("Sub", Scalar(1), c), delta));
                Finish("Where", small, left, right);
                break;
            }
            case OperationKind.Deg2Rad or OperationKind.Rad2Deg:
                Finish("Mul", x, Scalar((float)(operation.Kind == OperationKind.Deg2Rad ? Math.PI / 180 : 180 / Math.PI)));
                break;
            case OperationKind.LogSigmoidBuffer:
                Finish("Exp", Emit("Neg", Emit("Abs", x)));
                break;
            case OperationKind.PReluGradient or OperationKind.PReluSlopeGradient:
                string preluZero = Scalar(0);
                bool preluSlope = operation.Kind == OperationKind.PReluSlopeGradient;
                Finish("Where", Emit("Greater", inputs[1], preluZero), preluSlope ? preluZero : x,
                    Emit("Mul", x, inputs[preluSlope ? 1 : 2]));
                break;
            case OperationKind.LogSigmoid:
                Finish("Neg", Emit("Softplus", Emit("Neg", x)));
                break;
            case OperationKind.Sinc:
                string angle = Emit("Mul", Scalar(MathF.PI), x);
                Finish("Where", Emit("Equal", x, Scalar(0)), Scalar(1), Emit("Div", Emit("Sin", angle), angle));
                break;
            case OperationKind.Logit:
                string p = operation is LogOdds { Epsilon: { } e } ? Emit("Clip", x, Scalar(e), Scalar(1 - e)) : x;
                Finish("Log", Emit("Div", p, Emit("Sub", Scalar(1), p)));
                break;
            case OperationKind.BesselK0 or OperationKind.BesselK1 or OperationKind.ScaledBesselK0 or OperationKind.ScaledBesselK1:
            case OperationKind.BesselI0 or OperationKind.BesselI1 or OperationKind.ScaledBesselI0 or OperationKind.ScaledBesselI1:
                Finish("Where", Bessel(operation.Kind, x, Emit, Scalar));
                break;
            case OperationKind.InverseErf or OperationKind.NormalQuantile:
                Finish("Where", InverseProbability(operation.Kind, x, Emit, Scalar));
                break;
            case OperationKind.Entropy:
            {
                string entropyZero = Scalar(0);
                string contribution = Emit("Mul", Emit("Neg", x), PositiveLog(x, Emit, Scalar));
                string nonzero = Emit("Where", Emit("Less", x, entropyZero), Scalar(float.NegativeInfinity), contribution);
                Finish("Where", Emit("Equal", x, entropyZero), entropyZero, nonzero);
                break;
            }
            case OperationKind.Erfc or OperationKind.Erfcx or OperationKind.NormalCdf or OperationKind.LogNormalCdf:
                Finish("Where", Probability(operation.Kind, x, Emit, Scalar));
                break;
            case OperationKind.Log1P:
                Finish("Where", Log1P(x));
                break;
            case OperationKind.ExpM1:
                // exp(x) rounding to exactly one must return x. Near zero, restore the
                // lost low bits from x / log(exp(x)). Use ordinary subtraction away from zero.
                string one = Scalar(1);
                string exp = Emit("Exp", x);
                string difference = Emit("Sub", exp, one);
                string corrected = Emit("Mul", difference, Emit("Div", x, Emit("Log", exp)));
                string near = Emit("Less", Emit("Abs", x), Scalar(.5f));
                Finish("Where", Emit("Equal", exp, one), x, Emit("Where", near, corrected, difference));
                break;
            case OperationKind.XLogY or OperationKind.XLog1PY:
                string y = inputs[1], zero = Scalar(0);
                string logarithm = operation.Kind == OperationKind.XLogY ? Emit("Log", y) : Emit("Where", Log1P(y));
                // A NaN second argument takes precedence over the zero multiplier.
                string product = Emit("Where", Emit("Equal", x, zero), zero, Emit("Mul", x, logarithm));
                Finish("Where", Emit("IsNaN", y), y, product);
                break;
            case OperationKind.LogAddExp or OperationKind.LogAddExp2:
            {
                // The smaller exponent is always non-positive. Equal infinities need a
                // zero difference rather than NaN. Log1P preserves small contributions.
                string other = inputs[1];
                string deltaAbs = Emit("Abs", Emit("Sub", x, other));
                string exponent = Emit("Neg", Emit("Where", Emit("Equal", x, other), Scalar(0), deltaAbs));
                string? scale = operation.Kind == OperationKind.LogAddExp2 ? Scalar(MathF.Log(2)) : null;
                if (scale != null) exponent = Emit("Mul", exponent, scale);
                string tail = Emit("Where", Log1P(Emit("Exp", exponent)));
                if (scale != null) tail = Emit("Div", tail, scale);
                Finish("Add", Emit("Max", x, other), tail);
                break;
            }
            case OperationKind.Hypot:
            {
                // Square only the ratio in [0, 1]. Straight squaring would overflow
                // long before the norm does. Infinity takes priority over NaN.
                string ax = Emit("Abs", x), ay = Emit("Abs", inputs[1]);
                string larger = Emit("Greater", ax, ay);
                string hi = Emit("Where", larger, ax, ay), lo = Emit("Where", larger, ay, ax);
                string ratio = Emit("Div", lo, hi);
                string norm = Emit("Mul", hi, Emit("Sqrt", Emit("Add", Scalar(1), Emit("Mul", ratio, ratio))));
                string origin = Scalar(0);
                norm = Emit("Where", Emit("Equal", Emit("Add", ax, ay), origin), origin, norm);
                norm = Emit("Where", Emit("IsInf", ay), ay, norm);
                Finish("Where", Emit("IsInf", ax), ax, norm);
                break;
            }
            case OperationKind.Heaviside:
            {
                string origin = Scalar(0);
                // ORT CPU turns -0 into +0 in the true branch of Where.
                Finish("Where", Emit("Not", Emit("Equal", x, origin)),
                    Emit("Where", Emit("Greater", x, origin), Scalar(1), origin), inputs[1]);
                break;
            }
            case OperationKind.FMin or OperationKind.FMax:
            {
                // If just one operand is NaN, keep the other. ONNX Min/Max alone
                // cannot express that rule consistently across execution providers.
                string other = inputs[1];
                bool minimum = operation.Kind == OperationKind.FMin;
                string choose = Emit("Or", Emit("IsNaN", other), Emit(minimum ? "Less" : "Greater", x, other));
                string origin = Scalar(0);
                string single = Emit("Not", Emit("And", Emit("Equal", x, origin), Emit("Equal", other, origin)));
                // Only pass data through false branches of Where, which preserve the
                // sign of zero in ORT. Keep both zero operands for an exact tie. For
                // fmax, adding -0 is neutral and the sum of opposite zeros is +0.
                // For fmin, use the same sum in the negated domain.
                string left = Emit("Where", Emit("And", single, Emit("Not", choose)), origin,
                    minimum ? x : Emit("Neg", x));
                string right = Emit("Where", Emit("And", single, choose), origin, minimum ? other : Emit("Neg", other));
                left = Emit("Neg", left);
                right = Emit("Neg", right);
                if (minimum) Finish("Neg", Emit("Add", left, right));
                else Finish("Add", left, right);
                break;
            }
            default:
                throw new NotSupportedException("Unsupported pointwise composition.");
        }

        void Polynomial(OrthogonalPolynomial polynomial)
        {
            int degree = polynomial.Degree ?? OrthogonalPolynomial.MaximumDegree;
            if (degree == 0)
            {
                // Shape-only expansion preserves P0 = 1 for NaN and infinity too.
                Finish("Expand", Scalar(1), Emit("Shape", x));
                return;
            }
            var basis = polynomial.Basis;
            string unit = degree > 1 || polynomial.Shifted || basis is
                PolynomialFamily.ChebyshevV or PolynomialFamily.ChebyshevW or PolynomialFamily.Laguerre
                ? Scalar(1) : string.Empty;
            string argument = polynomial.Shifted ? Emit("Sub", Emit("Mul", x, Scalar(2)), unit) : x;
            bool twice = basis is PolynomialFamily.ChebyshevU or PolynomialFamily.ChebyshevV or PolynomialFamily.ChebyshevW
                or PolynomialFamily.HermiteH || degree > 1 && basis == PolynomialFamily.ChebyshevT;
            string multiplier = twice ? Emit("Mul", argument, Scalar(2)) : argument;
            string prior = unit;
            string value = basis switch
            {
                PolynomialFamily.ChebyshevV => Emit("Sub", multiplier, unit),
                PolynomialFamily.ChebyshevW => Emit("Add", multiplier, unit),
                PolynomialFamily.Laguerre => Emit("Sub", unit, argument),
                PolynomialFamily.ChebyshevU or PolynomialFamily.HermiteH => multiplier,
                _ => argument
            };
            string selected = unit;
            for (int n = 1; n <= degree; n++)
            {
                if (n > 1)
                {
                    string a = multiplier, b = prior;
                    if (basis is PolynomialFamily.Legendre or PolynomialFamily.Laguerre)
                    {
                        a = Emit(basis == PolynomialFamily.Legendre ? "Mul" : "Sub", Scalar(2 * n - 1), argument);
                        b = Emit("Mul", Scalar(n - 1), prior);
                    }
                    else if (basis is PolynomialFamily.HermiteH or PolynomialFamily.HermiteHe)
                    {
                        int weight = basis == PolynomialFamily.HermiteH ? 2 * (n - 1) : n - 1;
                        b = Emit("Mul", Scalar(weight), prior);
                    }
                    string term = Emit("Sub", Emit("Mul", a, value), b);
                    prior = value;
                    value = basis is PolynomialFamily.Legendre or PolynomialFamily.Laguerre
                        ? Emit("Div", term, Scalar(n)) : term;
                }
                // Tensor degrees are checked integers in the finite support before execution.
                // Each element selects its own term under ordinary multidirectional broadcasting.
                if (!polynomial.Degree.HasValue)
                    selected = Emit("Where", Emit("Equal", inputs[1], Scalar(n)), value, selected);
            }
            Finish("Identity", polynomial.Degree.HasValue ? value : selected);
        }

        // ORT CPU loses -0 in the true branch of Where. Keep the original value
        // in the false branch and invert the domain for a negative-zero fill.
        string Replace(string value, string condition, float replacement) =>
            replacement == 0 && float.IsNegative(replacement)
                ? Emit("Neg", Emit("Where", condition, Scalar(0), Emit("Neg", value)))
                : Emit("Where", condition, Scalar(replacement), value);

        string[] Log1P(string value) => LogOnePlus(value, Emit, Scalar);

        string Scalar(float value)
        {
            string name = newValue?.Invoke("scalar") ?? $"{node.Name}_c{serial++}";
            graph.Initializer.Add(new TensorProto { Name = name, DataType = (int)ScalarType.Float32, FloatData = { value } });
            return name;
        }

        string Emit(string op, params string[] operands)
        {
            string name = newNode?.Invoke("op") ?? $"{node.Name}_n{serial++}";
            graph.Node.Add(new NodeProto { Name = name, Domain = node.Domain, OpType = op, Input = { operands }, Output = { name } });
            return name;
        }

        void Finish(string op, params string[] operands)
        {
            node.OpType = op;
            node.Input.AddRange(operands);
        }
    }
}
