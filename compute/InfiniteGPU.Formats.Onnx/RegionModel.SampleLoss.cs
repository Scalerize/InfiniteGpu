using InfiniteGPU.Compute.Operators;
using Onnx;
using static InfiniteGPU.Compute.Operators.OperationKind;

namespace InfiniteGPU.Formats.Onnx;

public static partial class RegionModel
{
    private static void LowerSampleLoss(GraphProto graph, NodeProto node, SampleLoss loss, int elements)
    {
        var nodes = new List<NodeProto>();
        var expr = new OnnxExpression(node.Domain, new RegionNames(node.Name), nodes);
        string Call(string op, params string[] args) => expr.Call(op, args);
        string Scalar(float x) => expr.Constant(new() { DataType = (int)ScalarType.Float32, FloatData = { x } });
        string x = node.Input[loss.Gradient ? 1 : 0], y = node.Input[^1];
        string result;
        switch (loss.Kind)
        {
            case BinaryLogitsLoss:
                // Stable negative log-sigmoid, including logits outside the exp range.
                result = Call("Add", Call("Mul", Call("Sub", Scalar(1), y), x),
                    Call("Softplus", Call("Neg", x)));
                break;
            case SoftMarginLoss or SoftMarginGradient:
            {
                string ratio = Call("Exp", Call("Neg", Call("Mul", x, y)));
                if (!loss.Gradient)
                {
                    result = Call("Where", PointwiseModel.LogOnePlus(ratio, Call, Scalar));
                    break;
                }
                // Preserve ATen's overflow behavior in the explicit derivative.
                string numerator = Call("Neg", y);
                if (loss.Reduction == LossReduction.Mean)
                    numerator = Call("Mul", numerator, Scalar(1f / elements));
                string slope = Call("Div", Call("Mul", numerator, ratio), Call("Add", Scalar(1), ratio));
                expr.Assign(node.Output[0], "Mul", [node.Input[0], slope]);
                graph.Node.AddRange(nodes);
                return;
            }
            case HingeEmbeddingLoss:
            {
                string zero = Scalar(0);
                string hinge = Call("Max", Call("Sub", Scalar(loss.Margin), x), zero);
                // Labels outside {-1, +1} contribute both terms, as in ATen.
                result = Call("Add", Call("Where", Call("Equal", y, Scalar(1)), zero, hinge),
                    Call("Where", Call("Equal", y, Scalar(-1)), zero, x));
                break;
            }
            case MarginRankingLoss:
                result = Call("Max", Call("Add", Call("Mul", Call("Neg", y), Call("Sub", x, node.Input[1])),
                    Scalar(loss.Margin)), Scalar(0));
                break;
            case KullbackLeiblerLoss:
                if (loss.LogTarget) result = Call("Mul", Call("Exp", y), Call("Sub", y, x));
                else
                {
                    string zero = Scalar(0);
                    string entropy = Call("Where", Call("Equal", y, zero), zero, Call("Mul", y, Call("Log", y)));
                    result = Call("Sub", entropy, Call("Mul", y, x));
                }
                break;
            case PoissonLoss:
                result = loss.LogInput
                    ? Call("Sub", Call("Exp", x), Call("Mul", y, x))
                    : Call("Sub", x, Call("Mul", y, Call("Log", Call("Add", x, Scalar(loss.Epsilon)))));
                if (loss.Full)
                {
                    string stirling = Call("Add", Call("Sub", Call("Mul", y, Call("Log", y)), y),
                        Call("Mul", Scalar(.5f), Call("Log", Call("Mul", Scalar(2 * MathF.PI), y))));
                    result = Call("Add", result, Call("Where", Call("LessOrEqual", y, Scalar(1)), Scalar(0), stirling));
                }
                break;
            case CosineEmbeddingLoss:
            {
                string axis = expr.Vector(-1), epsilon = Scalar(1e-12f), other = node.Input[1];
                string Dot(string a, string b) => expr.Call("ReduceSum", [Call("Mul", a, b), axis], Integer("keepdims", 0));
                string Squared(string a) => Call("Add", Dot(a, a), epsilon);
                string cosine = Call("Div", Dot(x, other), Call("Sqrt", Call("Mul", Squared(x), Squared(other))));
                string one = Scalar(1), zero = Scalar(0);
                string positive = Call("Where", Call("Equal", y, one), Call("Sub", one, cosine), zero);
                string hinge = Call("Max", Call("Sub", cosine, Scalar(loss.Margin)), zero);
                result = Call("Add", positive, Call("Where", Call("Equal", y, Scalar(-1)), hinge, zero));
                break;
            }
            case TripletMarginLoss:
            {
                string axis = expr.Vector(-1), epsilon = Scalar(loss.Epsilon), other = node.Input[1];
                string Distance(string a, string b) => expr.Call("ReduceL2",
                    [Call("Add", Call("Sub", a, b), epsilon), axis], Integer("keepdims", 0));
                string negative = Distance(x, y);
                if (loss.Swap) negative = Call("Min", negative, Distance(other, y));
                result = Call("Max", Call("Sub", Call("Add", Scalar(loss.Margin), Distance(x, other)), negative), Scalar(0));
                break;
            }
            default: throw new InvalidDataException("Unknown sample loss.");
        }
        if (loss.Reduction == LossReduction.None) expr.Assign(node.Output[0], "Identity", [result]);
        else expr.Assign(node.Output[0], loss.Reduction == LossReduction.Sum ? "ReduceSum" : "ReduceMean",
            [result], Integer("keepdims", 0));
        graph.Node.AddRange(nodes);
    }
}
