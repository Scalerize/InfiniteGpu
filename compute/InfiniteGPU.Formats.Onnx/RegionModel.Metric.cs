using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class RegionModel
{
    private static void LowerMetric(GraphProto graph, NodeProto node, VectorMetric op, MetricLayout layout,
        TensorSpec source, CancellationToken cancellation)
    {
        var nodes = new List<NodeProto>();
        var expr = new OnnxExpression(node.Domain, new RegionNames(node.Name), nodes);
        string Scalar(float x) => expr.Constant(new() { DataType = (int)ScalarType.Float32, FloatData = { x } });
        string target = node.Output[0];
        int first = op.Reverse ? 1 : 0;
        var left = node.Input[first];
        var right = op.Condensed ? left : node.Input[first + 1];
        if (op.Kind == OperationKind.CosineSimilarity)
        {
            string axis = expr.Vector(layout.Axis), epsilon = Scalar(op.Epsilon);
            string Unit(string x)
            {
                string length = expr.Call("ReduceL2", [x, axis]);
                return expr.Call("Div", [x, expr.Call("Max", [length, epsilon])]);
            }
            string inner = expr.Call("Mul", [Unit(left), Unit(right)]);
            expr.Assign(target, "ReduceSum", [inner, axis], Integer("keepdims", 0));
        }
        else if (op.UseProduct)
        {
            // PyTorch appends the two norm terms before MatMul. Replacing this by a
            // broadcast difference changes cancellation for nearly identical rows.
            int rank = source.Dimensions.Length;
            string axis = expr.Vector(-1);
            string Augment(string x, long rows, bool isLeft)
            {
                string norm = expr.Call("ReduceSum", [expr.Call("Mul", [x, x]), axis]);
                var shape = expr.Vector([.. source.Dimensions.AsSpan()[..^2], rows, 1]);
                var one = new TensorProto { DataType = (int)ScalarType.Float32, Dims = { 1 }, FloatData = { 1 } };
                string pad = expr.Call("ConstantOfShape", [shape], OnnxExpression.Value(one));
                return expr.Call("Concat", isLeft
                    ? [expr.Call("Mul", [x, Scalar(-2)]), norm, pad]
                    : [x, pad, norm], Integer("axis", -1));
            }
            left = Augment(left, source.Dimensions[^2], true);
            right = Augment(right, layout.Output.Dimensions[^1], false);
            long[] permutation = [.. Enumerable.Range(0, rank).Select(i => (long)i)];
            (permutation[^2], permutation[^1]) = (permutation[^1], permutation[^2]);
            right = expr.Call("Transpose", [right], Vector("perm", permutation));
            string dot = expr.Call("MatMul", [left, right]);
            expr.Assign(target, "Sqrt", [expr.Call("Clip", [dot, Scalar(0)])]);
        }
        else if (op.Condensed || op.Matrix)
        {
            var last = expr.Vector(-1);
            string? row = null, column = null, rowAxis = null;
            if (op.Condensed)
            {
                long pairs = (long)layout.Rows * (layout.Rows - 1) / 2;
                var a = new TensorProto { DataType = (int)ScalarType.Int64, Dims = { pairs, 1 } };
                var b = a.Clone();
                for (int i = 0; i < layout.Rows; ++i)
                {
                    cancellation.ThrowIfCancellationRequested();
                    for (int j = i + 1; j < layout.Rows; ++j)
                    {
                        a.Int64Data.Add(i);
                        b.Int64Data.Add(j);
                    }
                }
                row = expr.Constant(a);
                column = expr.Constant(b);
                left = expr.Call("GatherND", [left, row]);
                right = expr.Call("GatherND", [right, column]);
            }
            else
            {
                rowAxis = expr.Vector(-2);
                left = expr.Call("Unsqueeze", [left, rowAxis]);
                right = expr.Call("Unsqueeze", [right, expr.Vector(-3)]);
            }
            string delta = expr.Call("Sub", [left, right]);
            if (!op.Reverse) expr.Assign(target, "ReduceL2", [delta, last], Integer("keepdims", 0));
            else
            {
                string distance = node.Input[^1], zero = Scalar(0);
                string quotient = expr.Call("Div", [node.Input[0], distance]);
                string valid = expr.Call("Where", [expr.Call("Equal", [distance, zero]), zero, quotient]);
                string gradient = expr.Call("Mul", [delta, expr.Call("Unsqueeze", [valid, last])]);
                if (op.Condensed)
                {
                    string empty = expr.Call("ConstantOfShape", [expr.Vector([.. source.Dimensions])]);
                    string Scatter(string indices) => expr.Call("ScatterND", [empty, indices, gradient],
                        new AttributeProto { Name = "reduction", Type = AttributeProto.Types.AttributeType.String,
                            S = ByteString.CopyFromUtf8("add") });
                    expr.Assign(target, "Sub", [Scatter(row!), Scatter(column!)]);
                }
                else expr.Assign(target, "ReduceSum", [gradient, rowAxis!], Integer("keepdims", 0));
            }
        }
        else
        {
            string difference = expr.Call("Sub", [left, right]);
            if (op.Epsilon != 0) difference = expr.Call("Add", [difference, Scalar(op.Epsilon)]);
            string[] args = op.Kind == OperationKind.EuclideanDistance ? [difference] : [difference, expr.Vector(-1)];
            expr.Assign(target, "ReduceL2", args, Integer("keepdims", op.KeepDimensions ? 1 : 0));
        }
        graph.Node.AddRange(nodes);
    }
}
