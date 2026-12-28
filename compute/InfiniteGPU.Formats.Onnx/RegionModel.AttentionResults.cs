using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class RegionModel
{
    // Use ordinary operations for the extra row statistics and saved-tensor
    // derivatives. This path does not require a vendor flash-attention kernel.
    private static void LowerAttentionResults(GraphProto graph, NodeProto node, AttentionResult op,
        AttentionGeometry geometry, string?[] destinations)
    {
        var nodes = new List<NodeProto>();
        var expr = new OnnxExpression(node.Domain, new RegionNames(node.Name), nodes);
        int start = op.Backward ? 1 : 0;
        string query = HeadMajor(node.Input[start]), key = HeadMajor(node.Input[start + 1]);
        string value = HeadMajor(node.Input[start + 2]);
        string scale = Number(op.Layer.Scale ?? (float)(1 / Math.Sqrt(geometry.KeyWidth)));
        string logits = Mul(expr.Call("MatMul", [query, Swap(key)]), scale);
        if (op.Layer.Masked)
            logits = expr.Call("Add", [logits, node.Input[^1]]);
        if (op.Layer.Causal)
        {
            // ATen aligns the upper-left corner even for unequal token counts.
            string zero = expr.Long(0), one = expr.Long(1);
            string rows = expr.Call("Range", [zero, expr.Long(geometry.Queries), one]);
            rows = expr.Call("Unsqueeze", [rows, expr.Vector(1)]);
            string columns = expr.Call("Range", [zero, expr.Long(geometry.Keys), one]);
            string valid = expr.Call("GreaterOrEqual", [rows, columns]);
            logits = expr.Call("Where", [valid, logits, Number(float.NegativeInfinity)]);
        }
        string last = expr.Vector(-1);
        if (op.Backward)
        {
            string normalizer = op.Column ? node.Input[5] : expr.Call("Unsqueeze", [node.Input[5], last]);
            string probabilities = expr.Call("Exp", [expr.Call("Sub", [logits, normalizer])]);
            string dy = HeadMajor(node.Input[0]);
            if (destinations[2] is string dv)
                Product(dv, Swap(probabilities), dy);
            if (destinations[0] != null || destinations[1] != null || destinations is [_, _, _, not null])
            {
                string dot = expr.Call("ReduceSum", [Mul(dy, HeadMajor(node.Input[4])), last]);
                string dp = expr.Call("MatMul", [dy, Swap(value)]);
                string db = Mul(probabilities, expr.Call("Sub", [dp, dot]));
                if (destinations is [_, _, _, string bias]) expr.Assign(bias, "Identity", [db]);
                if (destinations[0] != null || destinations[1] != null)
                {
                    string ds = Mul(db, scale);
                    if (destinations[0] is string dq) Product(dq, ds, key);
                    if (destinations[1] is string dk) Product(dk, Swap(ds), query);
                }
            }
        }
        else
        {
            // A fully excluded row must have zero context and a finite zero
            // normalizer. Keep the subtract and divide safe even on this row.
            string maximum = expr.Call("ReduceMax", [logits, last]);
            string empty = expr.Call("Equal", [maximum, Number(float.NegativeInfinity)]);
            string shift = expr.Call("Where", [empty, Number(0), maximum]);
            string numerator = expr.Call("Exp", [expr.Call("Sub", [logits, shift])]);
            string sum = expr.Call("ReduceSum", [numerator, last]);
            string denominator = expr.Call("Where", [empty, Number(1), sum]);
            if (destinations[0] is string context)
                Product(context, expr.Call("Div", [numerator, denominator]), value);
            if (destinations[1] is string saved)
            {
                string normalizer = expr.Call("Add", [shift, expr.Call("Log", [denominator])]);
                if (op.Column) expr.Assign(saved, "Identity", [normalizer]);
                else expr.Assign(saved, "Squeeze", [normalizer, last]);
            }
        }
        graph.Node.AddRange(nodes);

        string Number(float x) => expr.Constant(new TensorProto { DataType = (int)ScalarType.Float32, FloatData = { x } });
        string Mul(string a, string b) => expr.Call("Mul", [a, b]);
        string Swap(string matrix) => expr.Call("Transpose", [matrix], Vector("perm", [0, 1, 3, 2]));
        string HeadMajor(string tensor) => op.SequenceMajor
            ? expr.Call("Transpose", [tensor], Vector("perm", [0, 2, 1, 3])) : tensor;
        void Product(string destination, string a, string b)
        {
            if (op.SequenceMajor)
                expr.Assign(destination, "Transpose", [expr.Call("MatMul", [a, b])], Vector("perm", [0, 2, 1, 3]));
            else expr.Assign(destination, "MatMul", [a, b]);
        }
    }
}
