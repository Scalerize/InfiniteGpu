using InfiniteGPU.Compute.Operators;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class RegionModel
{
    private static void LowerCovariance(GraphProto graph, NodeProto node, CovarianceMatrix op, ReadOnlySpan<long> shape)
    {
        var (variables, observations) = op.Extent(shape);
        var nodes = new List<NodeProto>();
        var expr = new OnnxExpression(node.Domain, new RegionNames(node.Name), nodes);
        string Scalar(float x) => expr.Constant(new TensorProto { DataType = 1, FloatData = { x } });
        string axis = expr.Vector(1);
        string x = shape.Length == 1
            ? expr.Call("Reshape", [node.Input[0], expr.Vector(1, observations)]) : node.Input[0];
        string mean = expr.Call("ReduceMean", [x, axis], Integer("keepdims", 1));
        string values = expr.Call("Sub", [x, mean]);
        string degrees = Scalar(observations - op.Correction);
        string product = expr.Call("MatMul", [values, expr.Call("Transpose", [values])]);
        string result = expr.Call("Div", [product, degrees]);
        if (op.Correlation)
        {
            if (variables == 1)
                result = expr.Call("Div", [result, result]);
            else
            {
                // Reuse the product diagonal so the covariance and standard deviations
                // use the same summation order, even on a tensor accelerator.
                var diagonal = new TensorProto { DataType = 7, Dims = { variables, 2 } };
                for (int i = 0; i < variables; i++)
                {
                    diagonal.Int64Data.Add(i);
                    diagonal.Int64Data.Add(i);
                }
                string variance = expr.Call("GatherND", [result, expr.Constant(diagonal)]);
                string std = expr.Call("Sqrt", [variance]);
                string rows = expr.Call("Unsqueeze", [std, axis]);
                result = expr.Call("Div", [expr.Call("Div", [result, rows]), std]);
                result = expr.Call("Where", [expr.Call("IsNaN", [result]), result,
                    expr.Call("Clip", [result, Scalar(-1), Scalar(1)])]);
            }
        }
        if (variables == 1) expr.Assign(node.Output[0], "Squeeze", [result, expr.Vector(0, 1)]);
        else expr.Assign(node.Output[0], "Identity", [result]);
        graph.Node.AddRange(nodes);
    }
}
