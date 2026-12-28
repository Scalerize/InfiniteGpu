using InfiniteGPU.Compute.Operators;
using static InfiniteGPU.Compute.Operators.OperationKind;

namespace InfiniteGPU.Formats.Onnx;

/// <summary>One lowering for explicit backward calls and the derivative of an imported graph.
/// All emitted primitives use standard ONNX operators available from opset 13.</summary>
internal static class ActivationGradientModel
{
    internal static string Lower(ActivationGradient operation, string g, string x,
        Func<string, string[], string> emit, Func<float, string> number, Func<string, string[], string>? finish = null)
    {
        string Result(string op, params string[] operands) => (finish ?? emit)(op, operands);
        string Op(string op, params string[] operands) => emit(op, operands);
        string Mul(string a, string b) => Op("Mul", a, b);
        string Add(string a, string b) => Op("Add", a, b);
        string Complement(string a) => Op("Sub", number(1), a);
        string Where(string test, string yes, string no) => Op("Where", test, yes, no);
        string scale, mask, sigmoid;
        switch (operation.Kind)
        {
            case ThresholdGradient:
                return Result("Where", Op("LessOrEqual", x, number(operation.Alpha)), number(0), g);
            case LeakyReluGradient:
            case RReluGradient:
                return Result("Where", Op("Greater", x, number(0)), g, Mul(g, number(operation.Alpha)));
            case HardTanhGradient:
                mask = Op("Or", Op("LessOrEqual", x, number(operation.Alpha)),
                    Op("GreaterOrEqual", x, number(operation.Beta)));
                return Result("Where", mask, number(0), g);
            case HardSigmoidGradient:
                mask = Op("And", Op("Greater", x, number(-3)), Op("Less", x, number(3)));
                return Result("Where", mask, Mul(g, number(1f / 6)), number(0));
            case HardSwishGradient:
                string three = number(3);
                scale = Add(Op("Div", x, three), number(.5f));
                return Result("Where", Op("LessOrEqual", x, number(-3)), number(0),
                    Where(Op("Less", x, three), Mul(g, scale), g));
            case ShrinkGradient:
                return Result("Where", Op("LessOrEqual", Op("Abs", x), number(operation.Alpha)), number(0), g);
            case SigmoidGradient:
                return Result("Mul", Mul(g, x), Complement(x));
            case TanhGradient:
                return Result("Mul", g, Complement(Mul(x, x)));
            case SwishGradient:
                sigmoid = Op("Sigmoid", x);
                return Result("Mul", Mul(g, sigmoid), Add(number(1), Mul(x, Complement(sigmoid))));
            case SoftplusGradient:
                string scaled = Mul(x, number(operation.Alpha));
                string exponential = Op("Exp", scaled);
                return Result("Where", Op("Greater", scaled, number(operation.Beta)), g,
                    Op("Div", Mul(g, exponential), Add(exponential, number(1))));
            case MishGradient:
                string t = Op("Tanh", Op("Softplus", x));
                scale = Mul(Mul(x, Op("Sigmoid", x)), Complement(Mul(t, t)));
                return Result("Mul", g, Add(t, scale));
            case EluGradient:
            case EluResultGradient:
                string alpha = number(operation.Alpha);
                scale = operation.Kind == EluGradient ? Mul(Op("Exp", x), alpha) : Add(x, alpha);
                return Result("Where", Op("LessOrEqual", x, number(0)), Mul(g, scale), g);
            case GeluGradient:
                string cdf = Mul(number(.5f), Add(number(1), Op("Erf", Mul(x, number(1f / MathF.Sqrt(2))))));
                string density = Mul(number(1f / MathF.Sqrt(2 * MathF.PI)), Op("Exp", Mul(number(-.5f), Mul(x, x))));
                return Result("Mul", g, Add(cdf, Mul(x, density)));
            case TanhGeluGradient:
                const float kappa = .044715f;
                string coefficient = number(MathF.Sqrt(2 / MathF.PI)), square = Mul(x, x);
                string tanh = Op("Tanh", Mul(coefficient, Add(x, Mul(number(kappa), Mul(square, x)))));
                string derivative = Mul(coefficient, Add(number(1), Mul(number(3 * kappa), square)));
                string half = number(.5f);
                string first = Mul(half, Add(number(1), tanh));
                string second = Mul(Mul(Mul(half, x), Complement(Mul(tanh, tanh))), derivative);
                return Result("Mul", g, Add(first, second));
            default:
                throw new NotSupportedException("Unsupported activation derivative.");
        }
    }
}
