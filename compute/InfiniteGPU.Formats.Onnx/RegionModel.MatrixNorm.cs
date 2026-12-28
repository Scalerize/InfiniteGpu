using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class RegionModel
{
    private static void LowerMatrixNorm(GraphProto graph, NodeProto node, PortableOperation op, TensorSpec input)
    {
        var layout = new MatrixNormLayout(op, input);
        var nodes = new List<NodeProto>();
        var expr = new OnnxExpression(node.Domain, new RegionNames(node.Name), nodes);
        string Scalar(float x) => expr.Constant(new() { DataType = (int)ScalarType.Float32, FloatData = { x } });
        string x = node.Input[0], y = node.Output[0];
        if (op is ColumnNorm columns)
        {
            var keep = Integer("keepdims", columns.KeepDimensions ? 1 : 0);
            string sums = expr.Call("ReduceSum", [expr.Call("Abs", [x]), expr.Vector(layout.Axis)], keep);
            string col = expr.Vector(layout.ColumnAxis);
            string extreme = expr.Call(columns.Minimum ? "ReduceMin" : "ReduceMax", [sums, col], keep);
            // Some providers discard NaN when finding an extremum. Absolute sums cannot
            // mix positive and negative infinity, so their total is NaN iff a column is NaN.
            string total = expr.Call("ReduceSum", [sums, col], keep);
            expr.Assign(y, "Where", [expr.Call("IsNaN", [total]), total, extreme]);
        }
        else
        {
            var norm = (SliceRenorm)op;
            string axes = expr.Vector([.. Enumerable.Range(0, input.Dimensions.Length)
                .Where(i => i != layout.Axis).Select(i => (long)i)]);
            string length = expr.Call("ReduceL2", [x, axes]);
            string limit = Scalar(norm.Maximum);
            string ratio = expr.Call("Div", [limit, expr.Call("Add", [length, Scalar(1e-7f)])]);
            string scale = expr.Call("Where", [expr.Call("Greater", [length, limit]), ratio, Scalar(1)]);
            expr.Assign(y, "Mul", [x, scale]);
        }
        graph.Node.AddRange(nodes);
    }

    private static void LowerBasis(GraphProto graph, NodeProto node, PowerBasis basis, TensorSpec input)
    {
        var nodes = new List<NodeProto>();
        var expr = new OnnxExpression(node.Domain, new RegionNames(node.Name), nodes);
        var columns = new string[basis.Columns];
        var shape = expr.Vector([.. input.Dimensions, 1]);
        var one = new TensorProto { DataType = (int)ScalarType.Float32, Dims = { 1 }, FloatData = { 1 } };
        columns[0] = expr.Call("ConstantOfShape", [shape], OnnxExpression.Value(one));
        columns[1] = expr.Call("Reshape", [node.Input[0], shape]);
        for (int i = 2; i < columns.Length; ++i)
            columns[i] = expr.Call("Mul", [columns[i - 1], columns[1]]);
        if (!basis.Ascending) Array.Reverse(columns);
        expr.Assign(node.Output[0], "Concat", columns, Integer("axis", -1));
        graph.Node.AddRange(nodes);
    }
}
