using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class RegionModel
{
    private static void LowerSliceUpdate(GraphProto graph, NodeProto node, SliceUpdate op, SliceUpdateLayout layout)
    {
        var names = new RegionNames(node.Name);
        var nodes = new List<NodeProto>();
        var expr = new OnnxExpression(node.Domain, names, nodes);
        var selection = op.Selection;
        int axis = layout.Axis;
        long[] order = [axis, .. Enumerable.Range(0, selection.Rank).Where(i => i != axis).Select(i => (long)i)];
        string Front(string operand) =>
            axis == 0 ? operand : expr.Call("Transpose", [operand], Vector("perm", order));
        string initial = op.ZeroBase
            ? expr.Call("ConstantOfShape", [expr.Vector([.. order.Select(i => op.Dimensions[(int)i])])])
            : Front(node.Input[0]);
        string updates = node.Input[^1];
        string indices;
        if (selection.RemoveAxis)
            indices = expr.Vector(layout.First);
        else
        {
            string rows = expr.Call("Range", [expr.Long(layout.First), expr.Long(layout.LastExclusive), expr.Long(selection.Steps[0])]);
            indices = expr.Call("Unsqueeze", [rows, expr.Vector(1)]);
            updates = Front(updates);
        }
        if (axis == 0)
            expr.Assign(node.Output[0], "ScatterND", [initial, indices, updates]);
        else
        {
            string result = expr.Call("ScatterND", [initial, indices, updates]);
            long[] inverse = new long[order.Length];
            for (int i = 0; i < order.Length; ++i) inverse[order[i]] = i;
            expr.Assign(node.Output[0], "Transpose", [result], Vector("perm", inverse));
        }
        graph.Node.AddRange(nodes);
    }
}
