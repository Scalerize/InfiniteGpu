using InfiniteGPU.Compute.Operators;
using static InfiniteGPU.Compute.Operators.OperationKind;

namespace InfiniteGPU.Runtime.LiteRT;

internal static partial class LiteModel
{
    private static void WritePointwise(LiteWriter writer, TensorRegion region, RegionStep step, int output)
    {
        var op = step.Operation;
        var inputs = step.Inputs;
        int x = inputs[0];
        var source = region.Values[x];
        var result = region.Values[output];
        if (source.Type != ScalarType.Float32) throw Unsupported(op);

        int Apply(LiteBuiltin kernel, ReadOnlySpan<int> values, TensorSpec? shape = null, int? target = null)
        {
            int value = target ?? writer.Value(shape ?? result);
            writer.Operator(kernel, values, value, null);
            return value;
        }

        int Test(OperationKind predicate, int a, int b, TensorSpec shape) =>
            Apply(Comparison(predicate), [a, b], new(ScalarType.Bool, shape.Dimensions.AsSpan()));

        var add = new LiteBuiltin(0, LiteOptions.Add);
        var sub = new LiteBuiltin(41, LiteOptions.Sub);
        var mul = new LiteBuiltin(18, LiteOptions.Mul);
        var div = new LiteBuiltin(42, LiteOptions.Div);
        var select = new LiteBuiltin(123, LiteOptions.SelectV2);
        var abs = new LiteBuiltin(101, LiteOptions.Abs);
        var max = new LiteBuiltin(55, LiteOptions.MaximumMinimum);
        var min = new LiteBuiltin(57, LiteOptions.MaximumMinimum);
        switch (op)
        {
            case TensorOperation { Kind: Rsqrt }:
                Apply(new(76), [x], target: output);
                break;
            case TensorOperation { Kind: AddRelu }:
                Apply(new(19), [Apply(add, inputs.AsSpan())], target: output);
                break;
            case TensorOperation { Kind: Rad2Deg or Deg2Rad }:
                float factor = (float)(op.Kind == Deg2Rad ? Math.PI / 180 : 180 / Math.PI);
                Apply(mul, [x, writer.Scalar(factor)], target: output);
                break;
            case TensorOperation { Kind: Log2 or Log10 }:
                int logged = Apply(new(73), [x]);
                Apply(div, [logged, writer.Scalar(MathF.Log(op.Kind == Log2 ? 2 : 10))], target: output);
                break;
            case TensorOperation { Kind: Trunc or Frac or TruncateDivide }:
                if (op.Kind == TruncateDivide) x = Apply(div, inputs.AsSpan());
                int positive = Test(Greater, x, writer.Scalar(0), result);
                int whole = Apply(select, [positive, Apply(new(8), [x]), Apply(new(104), [x])],
                    target: op.Kind == Frac ? null : output);
                if (op.Kind == Frac) Apply(sub, [x, whole], target: output);
                break;
            case TensorOperation { Kind: IsInf or IsFinite }:
                int magnitude = Apply(abs, [x], source);
                Apply(Comparison(op.Kind == IsInf ? Equal : Less), [magnitude, writer.Scalar(float.PositiveInfinity)],
                    target: output);
                break;
            case SignedInfinity sign:
                int infinity = writer.Scalar(sign.Positive ? float.PositiveInfinity : float.NegativeInfinity);
                Apply(Comparison(Equal), [x, infinity], target: output);
                break;
            case ActivationOperation { Kind: Softsign }:
                int denominator = Apply(add, [Apply(abs, [x]), writer.Scalar(1)]);
                Apply(div, [x, denominator], target: output);
                break;
            case ActivationOperation { Kind: HardSigmoid, Alpha: float slope, Beta: float intercept }:
                int scaled = Apply(mul, [x, writer.Scalar(slope)]);
                int shifted = Apply(add, [scaled, writer.Scalar(intercept)]);
                int relu = Apply(new(19), [shifted]);
                Apply(min, [relu, writer.Scalar(1)], target: output);
                break;
            case ActivationOperation { Kind: ThresholdedRelu, Alpha: float threshold }:
                int active = Test(Greater, x, writer.Scalar(threshold), source);
                Apply(select, [active, x, writer.Scalar(0)], target: output);
                break;
            case Swish swish:
                int argument = swish.Alpha == 1 ? x : Apply(mul, [x, writer.Scalar(swish.Alpha)]);
                Apply(mul, [x, Apply(new(14), [argument])], target: output);
                break;
            case Clip { Bounds: (0, 6) }:
                Apply(new(21), [x], target: output);
                break;
            case Clip { Bounds: (-1, 1) }:
                Apply(new(20), [x], target: output);
                break;
            case Clip { Bounds: { } limits }:
                int nonnegative = Apply(max, [x, writer.Scalar(limits.Lower)]);
                Apply(min, [nonnegative, writer.Scalar(limits.Upper)], target: output);
                break;
            case Clip { Minimum: true, Maximum: true }:
                int lower = Apply(max, [x, inputs[1]]);
                Apply(min, [lower, inputs[2]], target: output);
                break;
            case Clip { Minimum: false, Maximum: false }:
                Reshape(writer, x, result, output);
                break;
            case ScaledAddition { ScaleCount: 0 } addition:
                var b = region.Values[inputs[1]];
                int weighted = addition.Scale == 1 ? inputs[1] : Apply(mul, [inputs[1], writer.Scalar(addition.Scale)], b);
                int term = Apply(addition.Kind == AddCMul ? mul : div, [weighted, inputs[2]],
                    Broadcast(b, region.Values[inputs[2]]));
                Apply(add, [x, term], target: output);
                break;
            case TensorOperation { Kind: Lerp }:
                // ATen interpolates from the nearer endpoint to limit cancellation near weight one.
                var values = Broadcast(source, region.Values[inputs[1]]);
                var weights = region.Values[inputs[2]];
                int end = inputs[1], weight = inputs[2];
                int delta = Apply(sub, [end, x], values);
                int small = Test(Less, Apply(abs, [weight], weights), writer.Scalar(.5f), weights);
                int left = Apply(add, [x, Apply(mul, [weight, delta])]);
                int otherWeight = Apply(sub, [writer.Scalar(1), weight], weights);
                int right = Apply(sub, [end, Apply(mul, [otherWeight, delta])]);
                Apply(select, [small, left, right], target: output);
                break;
            default:
                throw Unsupported(op);
        }
    }
}
