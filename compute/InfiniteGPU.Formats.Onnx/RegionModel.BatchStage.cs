using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class RegionModel
{
    private static void LowerBatchStage(GraphProto graph, NodeProto node, BatchStage op, TensorSpec input, string?[] outputs)
    {
        var nodes = new List<NodeProto>();
        var expr = new OnnxExpression(node.Domain, new RegionNames(node.Name), nodes);
        var x = node.Input;
        long[] view = [.. Enumerable.Repeat(1L, input.Dimensions.Length)];
        view[1] = input.Dimensions[1];
        string? affine = null, axes = null;
        string View(string vector) => expr.Call("Reshape", [vector, affine ??= expr.Vector(view)]);
        string Reduce(string method, string value) => expr.Call(method,
            [value, axes ??= expr.Vector([0, .. Enumerable.Range(2, view.Length - 2).Select(i => (long)i)])],
            Integer("keepdims", 0));
        string Add(string a, string b) => expr.Call("Add", [a,b]);
        string Sub(string a, string b) => expr.Call("Sub", [a,b]);
        string Mul(string a, string b) => expr.Call("Mul", [a,b]);
        string Inv(string a) => expr.Call("Reciprocal", [a]);
        string VarianceInverse(string variance)
        {
            var epsilon = expr.Constant(new TensorProto { DataType = (int)ScalarType.Float32, FloatData = { op.Epsilon } });
            return Inv(expr.Call("Sqrt", [Add(variance, epsilon)]));
        }

        string[] values;
        switch (op.Function)
        {
            case BatchFunction.Variance:
            case BatchFunction.Statistics:
            {
                string mean = Reduce("ReduceMean", x[0]);
                string residual = Sub(x[0], View(mean));
                string variance = Reduce("ReduceMean", Mul(residual, residual));
                values = [mean, op.Function == BatchFunction.Statistics ? VarianceInverse(variance) : variance];
                break;
            }
            case BatchFunction.Apply:
                values = [Add(Mul(Mul(Sub(x[0], View(x[3])), View(x[4])), View(x[1])), View(x[2]))];
                break;
            case BatchFunction.Gather:
            case BatchFunction.GatherWeighted:
            {
                string rows = expr.Vector(0);
                string Sum(string tensor) => expr.Call("ReduceSum", [tensor, rows], Integer("keepdims", 0));
                bool weighted = op.Function == BatchFunction.GatherWeighted;
                string? counts = weighted ? expr.Call("Reshape", [x[3], expr.Vector(-1,1)]) : null;
                string? total = weighted ? Sum(x[3]) : null;
                // Equal shard counts cancel from both moments. For unequal
                // counts use the same normalized weights on the two reductions.
                string Average(string tensor) => counts != null
                    ? expr.Call("Div", [Sum(Mul(tensor, counts)), total!])
                    : expr.Call("ReduceMean", [tensor, rows], Integer("keepdims", 0));
                string mean = Average(x[1]);
                string difference = Sub(x[1], mean);
                string sigma = Inv(x[2]);
                // Each local sigma² already includes epsilon. It is not added again.
                string varianceWithEps = Average(Add(Mul(sigma, sigma), Mul(difference, difference)));
                values = [mean, Inv(expr.Call("Sqrt", [varianceWithEps]))];
                break;
            }
            case BatchFunction.ReduceGradient:
            {
                string dy = Reduce("ReduceSum", x[0]);
                string dot = Reduce("ReduceSum", Mul(x[0], Sub(x[1], View(x[2]))));
                values = [dy, dot, Mul(dot, x[3]), dy];
                break;
            }
            case BatchFunction.ApplyGradient:
            {
                string sizes = expr.Cast(x[7], (int)ScalarType.Float32);
                string reciprocal = Inv(expr.Call("ReduceSum", [sizes], Integer("keepdims", 0)));
                string average = Mul(x[5], reciprocal);
                string scale = Mul(Mul(Mul(x[3], x[3]), x[6]), reciprocal);
                string difference = Sub(x[1], View(x[2]));
                string adjusted = Sub(Sub(x[0], View(average)), Mul(difference, View(scale)));
                values = [Mul(adjusted, View(Mul(x[3], x[4])))];
                break;
            }
            default: throw new InvalidDataException("Unknown batch normalization stage.");
        }

        for (int i = 0; i < values.Length; ++i)
            if (outputs[i] is string name) expr.Assign(name, "Identity", [values[i]]);
        graph.Node.AddRange(nodes);
    }
}
