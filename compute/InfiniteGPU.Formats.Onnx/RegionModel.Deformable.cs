using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class RegionModel
{
    // One GridSample per offset group in the batch dimension. Packing taps next to
    // channels then turns the weighted sum into an ordinary grouped 1x1 convolution.
    private static void LowerDeformable(GraphProto graph, NodeProto node, DeformableConvolution op,
        TensorSpec image, TensorSpec filter, TensorSpec output)
    {
        var nodes = new List<NodeProto>();
        var expr = new OnnxExpression(node.Domain, new RegionNames(node.Name), nodes);
        string Scalar(float x) => expr.Constant(new TensorProto { DataType = 1, FloatData = { x } });
        string Reshape(string name, params long[] dims) => expr.Call("Reshape", [name, expr.Vector(dims)]);
        var input = image.Dimensions;
        var weights = filter.Dimensions;
        var shape = output.Dimensions;
        long batch = input[0] * op.OffsetGroups;
        long taps = weights[2] * weights[3];
        long height = shape[2], width = shape[3];
        string source = Reshape(node.Input[0], batch, input[1] / op.OffsetGroups, input[2], input[3]);
        string offsets = Reshape(node.Input[2], batch, 2 * taps, height, width);
        string zero = expr.Long(0), unit = expr.Long(1);
        string All(long size) => expr.Call("Range", [zero, expr.Long(size), unit]);
        string indices = All(taps);
        string Coordinate(int axis)
        {
            var window = op.Filter.Axes[axis];
            string tap = expr.Call(axis == 0 ? "Div" : "Mod", [indices, expr.Long(weights[3])]);
            string shift = expr.Call("Mul", [expr.Cast(tap, 1), Scalar(window.Dilation)]);
            string start = expr.Call("Sub", [shift, Scalar(window.Before)]);
            string cursor = expr.Call("Mul", [expr.Cast(All(shape[axis + 2]), 1), Scalar(window.Stride)]);
            string line = axis == 0 ? Reshape(cursor, 1, 1, height, 1) : Reshape(cursor, 1, 1, 1, width);
            string basePosition = expr.Call("Add", [line, Reshape(start, 1, taps, 1, 1)]);
            // ONNX offsets alternate y, x for each tap. GridSample expects normalized x, y.
            string offset = expr.Call("Slice", [offsets, expr.Vector(axis), expr.Vector(2 * taps),
                expr.Vector(1), expr.Vector(2)]);
            string location = expr.Call("Add", [basePosition, offset]);
            string center = expr.Call("Add", [location, Scalar(.5f)]);
            string scaled = expr.Call("Mul", [center, Scalar(2f / input[axis + 2])]);
            return Reshape(expr.Call("Sub", [scaled, Scalar(1)]), batch, taps * height, width, 1);
        }

        string grid = expr.Call("Concat", [Coordinate(1), Coordinate(0)], Integer("axis", 3));
        graph.Node.AddRange(nodes);
        nodes.Clear();
        var sample = new NodeProto
        {
            Name = node.Name + "_grid", OpType = "GridSample", Input = { source, grid },
            Output = { node.Name + "_patches" }
        };
        LowerGrid(graph, sample, new GridSampling(4, GridInterpolation.Linear, GridPadding.Zeros, false));
        graph.Node.Add(sample);
        string patches = sample.Output[0];
        if (op.Modulated)
        {
            string mask = Reshape(node.Input[^1], batch, 1, height * taps, width);
            patches = expr.Call("Mul", [patches, mask]);
        }
        string packed = Reshape(patches, input[0], input[1] * taps, height, width);
        string kernel = Reshape(node.Input[1], weights[0], weights[1] * taps, 1, 1);
        graph.Node.AddRange(nodes);

        var conv = new NodeProto { Name = node.Name, OpType = "Conv", Input = { packed, kernel }, Output = { node.Output[0] } };
        if (op.Filter.HasBias) conv.Input.Add(node.Input[3]);
        AddConvolutionAttributes(conv, new Convolution(2, op.Filter.Groups, op.Filter.HasBias, [], [], []));
        graph.Node.Add(conv);
    }
}
