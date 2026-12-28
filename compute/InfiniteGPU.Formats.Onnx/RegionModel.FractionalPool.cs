using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class RegionModel
{
    private static void LowerFractionalPool(GraphProto graph, NodeProto node, TensorSpec input,
        FractionalPoolLayout layout, string? values, string? indices, CancellationToken token)
    {
        var nodes = new List<NodeProto>();
        var expr = new OnnxExpression(node.Domain, new RegionNames(node.Name), nodes);
        var op = layout.Operation;
        int rank = op.SpatialRank;
        string samples = expr.Call("Reshape", [node.Input[1], expr.Vector(layout.Channels, rank)]);
        string Scalar(float x) => expr.Constant(new TensorProto { DataType = 1, FloatData = { x } });
        var offsets = new long[layout.Width];
        string? origin = null;
        int inStride = 1, outStride = 1, kernelStride = 1;
        for (int d = rank - 1; d >= 0; --d)
        {
            int length = (int)input.Dimensions[input.Dimensions.Length - rank + d];
            int count = (int)op.OutputSize[d];
            int kernel = (int)op.Kernel[d];
            var grid = new TensorProto { DataType = 1, Dims = { layout.Windows } };
            for (int i = 0; i < layout.Windows; i++)
            {
                if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                grid.FloatData.Add(i / outStride % count);
            }
            for (int i = 0; i < offsets.Length; ++i)
            {
                if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                offsets[i] += i / kernelStride % kernel * inStride;
            }

            // PyTorch stores the two channels as W,H, and three as D,H,W.
            var lane = expr.Vector(rank == 2 ? 1 - d : d);
            var phase = expr.Call("Gather", [samples, lane], Integer("axis", 1));
            string coordinate = expr.Constant(grid);
            string alpha = Scalar(count == 1 ? 0 : (float)(length - kernel) / (count - 1));
            string Shift(string index) => expr.Call("Floor", [expr.Call("Mul", [index, alpha])]);
            string start = expr.Call("Sub", [Shift(expr.Call("Add", [phase, coordinate])), Shift(phase)]);
            // The final window always abuts the far edge, also for a single window.
            string final = expr.Call("Equal", [coordinate, Scalar(count - 1)]);
            string bounded = expr.Call("Where", [final, Scalar(length - kernel), start]);
            string stride = expr.Call("Mul", [expr.Cast(bounded, (int)ScalarType.Int64), expr.Long(inStride)]);
            origin = origin == null ? stride : expr.Call("Add", [origin, stride]);
            inStride *= length;
            outStride *= count;
            kernelStride *= kernel;
        }
        string coordinates = expr.Call("Add", [expr.Call("Unsqueeze", [origin!, expr.Vector(2)]), expr.Vector(offsets)]);
        string flat = expr.Call("Reshape", [node.Input[0], expr.Vector(layout.Channels, layout.Volume)]);
        string table = expr.Call("Reshape", [coordinates, expr.Vector(layout.Channels, layout.Windows * layout.Width)]);
        string gathered = expr.Call("GatherElements", [flat, table], Integer("axis", 1));
        string shaped = expr.Call("Reshape", [gathered, expr.Vector(layout.Channels, layout.Windows, layout.Width)]);
        SelectPoolOutputs(expr, shaped, coordinates, layout.Output, values, indices);
        graph.Node.AddRange(nodes);
    }
}
