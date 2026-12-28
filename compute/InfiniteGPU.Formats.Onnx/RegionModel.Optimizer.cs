using InfiniteGPU.Compute.Operators;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class RegionModel
{
    private static void LowerOptimizer(GraphProto graph, NodeProto node, OptimizerProjection op, string?[] destinations)
    {
        var nodes = new List<NodeProto>();
        var expr = new OnnxExpression(node.Domain, new RegionNames(node.Name), nodes);
        var values = new Dictionary<int,string>();
        string Number(float value)
        {
            int bits = BitConverter.SingleToInt32Bits(value);
            if (!values.TryGetValue(bits, out string? result))
                values[bits] = result = expr.Constant(new TensorProto
                    { DataType = (int)ScalarType.Float32, FloatData = { value } });
            return result;
        }

        string Add(string a, string b) => expr.Call("Add", [a,b]);
        string Sub(string a, string b) => expr.Call("Sub", [a,b]);
        string Mul(string a, string b) => expr.Call("Mul", [a,b]);
        string Div(string a, string b) => expr.Call("Div", [a,b]);
        string Sqrt(string a) => expr.Call("Sqrt", [a]);
        void Set(int port, string source)
        {
            if (destinations[port] is string name) expr.Assign(name, "Identity", [source]);
        }

        var x = node.Input;
        // With no scaling requested, the source gradient is unchanged, even
        // when the optimizer itself flips its sign or adds weight decay.
        Set(1, x[1]);
        if (op.Family == OptimizerFamily.Adagrad && !op.TensorRate) Set(3, x[3]);
        bool update = destinations[0] != null;
        bool moments = destinations[2] != null ||
            op.Family is OptimizerFamily.Adam or OptimizerFamily.AdamW && (destinations[3] != null || destinations[4] != null);
        if (!update && !moments)
        {
            graph.Node.AddRange(nodes);
            return;
        }

        string gradient = op.Maximize ? expr.Call("Neg", [x[1]]) : x[1];
        string rate = op.TensorRate ? x[^1] : Number(op.Rate);
        string parameter = x[0];
        if (op.WeightDecay != 0)
        {
            if (op.Family == OptimizerFamily.AdamW)
                parameter = Mul(parameter, Sub(Number(1), Mul(rate, Number(op.WeightDecay))));
            else
                gradient = Add(gradient, Mul(parameter, Number(op.WeightDecay)));
        }
        switch (op.Family)
        {
            case OptimizerFamily.Sgd:
            {
                string buffer = op.FirstStep ? gradient :
                    Add(Mul(x[2], Number(op.Momentum)), Mul(gradient, Number(1 - op.Dampening)));
                Set(2, buffer);
                if (update)
                {
                    string direction = op.Nesterov ? Add(gradient, Mul(buffer, Number(op.Momentum))) : buffer;
                    Set(0, Sub(parameter, Mul(rate, direction)));
                }
                break;
            }
            case OptimizerFamily.Adagrad:
            {
                string sum = Add(x[2], Mul(gradient, gradient));
                Set(2, sum);
                if (update)
                {
                    if (op.RateDecay != 0)
                        rate = Div(rate, Add(Number(1), Mul(Sub(x[3], Number(1)), Number(op.RateDecay))));
                    Set(0, Sub(parameter, Div(Mul(rate, gradient), Add(Sqrt(sum), Number(op.Epsilon)))));
                }
                break;
            }
            default:
            {
                // Both forms of lerp avoid cancellation close to the chosen endpoint.
                string delta = Sub(gradient, x[2]);
                string mean = op.Beta1 > .5f
                    ? Add(x[2], Mul(Number(1 - op.Beta1), delta))
                    : Sub(gradient, Mul(Number(op.Beta1), delta));
                string square = Add(Mul(x[3], Number(op.Beta2)),
                    Mul(Mul(Number(1 - op.Beta2), gradient), gradient));
                string maximum = expr.Call("Max", [x[4],square]);
                Set(2, mean);
                Set(3, square);
                Set(4, maximum);
                if (update)
                {
                    string Correction(float beta) => Sub(Number(1), expr.Call("Pow", [Number(beta), x[5]]));
                    string stepSize = Div(rate, Correction(op.Beta1));
                    string divisor = Add(Div(Sqrt(maximum), Sqrt(Correction(op.Beta2))), Number(op.Epsilon));
                    Set(0, Sub(parameter, Div(Mul(stepSize, mean), divisor)));
                }
                break;
            }
        }
        graph.Node.AddRange(nodes);
    }
}
