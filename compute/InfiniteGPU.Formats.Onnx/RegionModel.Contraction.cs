using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class RegionModel
{
    private static void LowerContraction(GraphProto graph, NodeProto node, DenseContraction op, TensorSpec[] inputs)
    {
        var layout = new ContractionLayout(op, inputs);
        var nodes = new List<NodeProto>();
        var expr = new OnnxExpression(node.Domain, new RegionNames(node.Name), nodes);
        string a = node.Input[0], b = node.Input[1], output = node.Output[0];
        string Reshape(string value, params long[] shape) => expr.Call("Reshape", [value, expr.Vector(shape)]);
        switch (op.Kind)
        {
            case OperationKind.CrossProduct:
            {
                string next = expr.Vector(1, 2, 0), previous = expr.Vector(2, 0, 1);
                string Rotate(string input, string order) =>
                    expr.Call("Gather", [input, order], Integer("axis", layout.Axis));
                string positive = expr.Call("Mul", [Rotate(a, next), Rotate(b, previous)]);
                string negative = expr.Call("Mul", [Rotate(a, previous), Rotate(b, next)]);
                expr.Assign(output, "Sub", [positive, negative]);
                break;
            }
            case OperationKind.KroneckerProduct:
            {
                if (inputs[0].Dimensions.IsEmpty || inputs[1].Dimensions.IsEmpty)
                {
                    expr.Assign(output, "Mul", [a, b]);
                    break;
                }
                int rank = layout.Output.Dimensions.Length;
                string Expand(int slot)
                {
                    var dims = inputs[slot].Dimensions;
                    var shape = Enumerable.Repeat(1L, 2 * rank).ToArray();
                    for (int i = 0; i < dims.Length; ++i)
                        shape[2 * (rank - dims.Length + i) + slot] = dims[i];
                    return Reshape(node.Input[slot], shape);
                }
                string values = expr.Call("Mul", [Expand(0), Expand(1)]);
                expr.Assign(output, "Reshape", [values, expr.Vector(layout.Output.Dimensions.ToArray())]);
                break;
            }
            case OperationKind.BilinearProduct:
            {
                var weights = inputs[2].Dimensions;
                long batch = inputs[0].Bytes / sizeof(float) / weights[1];
                var left = Reshape(a, batch, 1, 1, weights[1]);
                var basis = Reshape(node.Input[2], 1, weights[0], weights[1], weights[2]);
                var right = Reshape(b, batch, 1, weights[2], 1);
                var projected = expr.Call("MatMul", [left, basis]);
                var result = expr.Call("MatMul", [projected, right]);
                var shape = expr.Vector(layout.Output.Dimensions.ToArray());
                if (inputs.Length == 3) expr.Assign(output, "Reshape", [result, shape]);
                else expr.Assign(output, "Add", [expr.Call("Reshape", [result, shape]), node.Input[3]]);
                break;
            }
            case OperationKind.MultiDot:
            {
                var values = node.Input.ToList();
                for (int i = 0; i < layout.Chain.Length; ++i)
                {
                    var pair = layout.Chain[i];
                    string[] operands = [values[pair.Left], values[pair.Right]];
                    if (i + 1 == layout.Chain.Length) expr.Assign(output, "MatMul", operands);
                    else values.Add(expr.Call("MatMul", operands));
                }
                break;
            }
            default: throw new InvalidDataException("Unknown tensor product.");
        }
        graph.Node.AddRange(nodes);
    }
}
