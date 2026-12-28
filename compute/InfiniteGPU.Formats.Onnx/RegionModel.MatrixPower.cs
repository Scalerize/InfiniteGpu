using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class RegionModel
{
    private static void LowerMatrixPower(GraphProto graph, NodeProto node, MatrixPower operation, TensorSpec input)
    {
        var nodes = new List<NodeProto>();
        var expression = new OnnxExpression(node.Domain, new RegionNames(node.Name), nodes);
        string x = node.Input[0], output = node.Output[0];
        switch (operation.Exponent)
        {
            case 0:
                // Emit a matrix of ones on the diagonal without embedding a quadratic initializer.
                if (input.Dimensions.Length == 2)
                {
                    expression.Assign(output, "EyeLike", [x]);
                    break;
                }
                long n = input.Dimensions[^1];
                var zero = expression.Call("ConstantOfShape", [expression.Vector(n, n)]);
                var identity = expression.Call("EyeLike", [zero]);
                expression.Assign(output, "Expand", [identity, expression.Call("Shape", [x])]);
                break;
            case 1:
                expression.Assign(output, "Identity", [x]);
                break;
            case 3:
                expression.Assign(output, "MatMul", [expression.Call("MatMul", [x, x]), x]);
                break;
            default:
                // Preserve evaluation order, including for non-commuting roundoff errors.
                string factor = x;
                string? accumulated = null;
                for (int bits = operation.Exponent; bits > 0; bits >>= 1)
                {
                    if ((bits & 1) != 0)
                        accumulated = accumulated == null ? factor : expression.Call("MatMul", [accumulated, factor]);
                    if (bits > 1) factor = expression.Call("MatMul", [factor, factor]);
                }
                nodes[^1].Output[0] = output;
                break;
        }
        graph.Node.AddRange(nodes);
    }
}
