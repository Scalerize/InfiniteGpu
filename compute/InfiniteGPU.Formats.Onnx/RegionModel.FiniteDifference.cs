using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class RegionModel
{
    private static void LowerDerivative(GraphProto graph, NodeProto node, FiniteDifference op, TensorSpec source,
        CancellationToken token)
    {
        int n = op.Length(source.Dimensions.AsSpan());
        int axis = op.Axis;
        long[] shape = [.. Enumerable.Repeat(1L, source.Dimensions.Length)];
        shape[axis] = n;
        var nodes = new List<NodeProto>();
        var expr = new OnnxExpression(node.Domain, new RegionNames(node.Name), nodes);
        string Scalar(float x) => expr.Constant(new TensorProto { DataType = 1, FloatData = { x } });
        string Apply(string operation, string a, string b) => expr.Call(operation, [a, b]);
        string Gather(string field, string indices, int dimension) =>
            expr.Call("Gather", [field, indices], Integer("axis", dimension));
        string Indices(int offset)
        {
            long[] indices = new long[n];
            for (int i = 0; i < n; ++i)
            {
                if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                indices[i] = n == 2 ? offset : Math.Clamp(i - 1, 0, n - 3) + offset;
            }
            return expr.Vector(indices);
        }
        string Endpoint(int index)
        {
            var flags = new int[n];
            flags[index] = 1;
            return expr.Constant(new TensorProto { DataType = (int)ScalarType.Bool, Dims = { shape }, Int32Data = { flags } });
        }

        string geometry = op.Coordinates ? expr.Vector(shape) : string.Empty;
        string Coord(string index) => Apply("Reshape", Gather(node.Input[1], index, 0), geometry);
        string first = Indices(0), second = Indices(1);
        string a = Gather(node.Input[0], first, axis), b = Gather(node.Input[0], second, axis);
        string middle = op.Coordinates ? Coord(second) : string.Empty;
        string h0 = op.Coordinates ? Apply("Sub", middle, Coord(first)) : Scalar(op.Spacing!.Value);
        string left = Apply("Div", Apply("Sub", b, a), h0);
        if (n == 2)
        {
            expr.Assign(node.Output[0], "Identity", [left]);
            graph.Node.AddRange(nodes);
            return;
        }

        string third = Indices(2);
        string c = Gather(node.Input[0], third, axis);
        string h1 = op.Coordinates ? Apply("Sub", Coord(third), middle) : h0;
        string right = Apply("Div", Apply("Sub", c, b), h1);
        // The three-point interpolating quadratic has a weighted mean slope at
        // the middle point. Reflecting that slope about each secant gives the two
        // second-order one-sided derivatives, even on a nonuniform grid.
        string two = Scalar(2);
        string center = op.Coordinates
            ? Apply("Div", Apply("Add", Apply("Mul", left, h1), Apply("Mul", right, h0)), Apply("Add", h0, h1))
            : Apply("Div", Apply("Sub", c, a), Apply("Mul", two, h0));
        if (op.EdgeOrder == 2)
        {
            left = Apply("Sub", Apply("Mul", two, left), center);
            right = Apply("Sub", Apply("Mul", two, right), center);
        }
        string start = expr.Call("Where", [Endpoint(0), left, center]);
        expr.Assign(node.Output[0], "Where", [Endpoint(n - 1), right, start]);
        graph.Node.AddRange(nodes);
    }
}
