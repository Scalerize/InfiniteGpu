using InfiniteGPU.Compute.Operators;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

internal static class CacheExpression
{
    internal static void Emit(NodeProto node, CacheUpdate update, int rank, long capacity, long count,
        IOnnxNames names, List<NodeProto> nodes)
    {
        var expr = new OnnxExpression(node.Domain, names, nodes);
        string Along(string vector, int dimension)
        {
            long[] axes = [.. Enumerable.Range(0, rank).Where(i => i != dimension).Select(i => (long)i)];
            return expr.Call("Unsqueeze", [vector, expr.Vector(axes)]);
        }

        string zero = expr.Long(0);
        string steps = expr.Call("Range", [zero, expr.Long(count), expr.Long(1)]);
        string positions = Along(steps, update.Axis);
        if (update.Positioned)
        {
            string starts = node.Input[2];
            string length = expr.Long(capacity);
            // Reduce before adding the step. An Int64.MaxValue start cannot overflow.
            if (update.Circular) starts = expr.Call("Mod", [starts, length]);
            else
            {
                string before = expr.Call("Less", [starts, zero]);
                string beyond = expr.Call("Greater", [starts, expr.Long(capacity - count)]);
                // Force invalid writes out of range instead of letting ScatterElements wrap negatives.
                starts = expr.Call("Where", [expr.Call("Or", [before, beyond]), length, starts]);
            }
            positions = expr.Call("Add", [Along(starts, 0), positions]);
            if (update.Circular) positions = expr.Call("Mod", [positions, length]);
        }
        string indices = expr.Call("Expand", [positions, expr.Call("Shape", [node.Input[1]])]);
        expr.Assign(node.Output[0], "ScatterElements", [node.Input[0], indices, node.Input[1]],
            OnnxExpression.Integer("axis", update.Axis));
    }
}
