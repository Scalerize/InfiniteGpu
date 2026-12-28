using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class RegionModel
{
    private static void LowerProductProjection(GraphProto graph, NodeProto node, PortableOperation operation,
        TensorSpec[] inputs)
    {
        var layout = new AdjointProductLayout(operation, inputs);
        var nodes = new List<NodeProto>();
        var expr = new OnnxExpression(node.Domain, new RegionNames(node.Name), nodes);
        string y = node.Input[0], x = node.Input[1], w = node.Input[2];
        string target = node.Output[0];
        int rank = inputs[0].Dimensions.Length;
        var spatial = Enumerable.Range(2, rank - 2).Select(i => (long)i).ToArray();

        switch (operation)
        {
            case TemporalConvolution temporal:
                string response = Convolve(temporal.Window, Move(y, 1, 2, 0), Move(x, 2, 1, 0), w);
                ReturnMoved(response, 2, 0, 1);
                break;
            case ProductGradient matrix:
                Product(matrix);
                break;
            case ConvolutionGradient conv:
                Window(conv);
                break;
            default:
                throw new InvalidDataException("Unknown matrix projection.");
        }
        graph.Node.AddRange(nodes);

        void Product(ProductGradient op)
        {
            if (op.Projection == 2)
            {
                Sum(Enumerable.Range(0, rank - 1).Select(i => (long)i).ToArray());
                return;
            }
            long[] transpose = [.. Enumerable.Range(0, rank - 2).Select(i => (long)i), rank - 1, rank - 2];
            if (op.Projection == 0)
                expr.Assign(target, "MatMul", [y, op.Linear ? w : Move(w, transpose)]);
            else if (!op.Linear)
                expr.Assign(target, "MatMul", [Move(x, transpose), y]);
            else
            {
                string dy = expr.Call("Reshape", [y, expr.Vector(-1, inputs[0].Dimensions[^1])]);
                string data = expr.Call("Reshape", [x, expr.Vector(-1, inputs[1].Dimensions[^1])]);
                expr.Assign(target, "MatMul", [Move(dy, 1, 0), data]);
            }
        }

        void Window(ConvolutionGradient op)
        {
            if (op.Projection == 2)
            {
                Sum(op.Temporal ? [0, 1] : [0, ..spatial]);
                return;
            }
            if (op.Projection == 0)
            {
                if (op.Temporal)
                    ReturnMoved(Convolve(layout.InputWindow!, Move(y, 1, 2, 0), Move(w, 2, 1, 0)), 2, 0, 1);
                else
                {
                    expr.Assign(target, "ConvTranspose", [y, w]);
                    AddConvolutionAttributes(nodes[^1], layout.InputWindow!);
                }
                return;
            }
            // Fold groups into the input channel axis of the auxiliary
            // convolution. The group count remains the forward group count.
            long groups = op.Window.Groups;
            string image;
            if (groups > 1)
            {
                var dims = inputs[1].Dimensions;
                long[] axes = [.. dims.AsSpan()[2..]];
                string grouped = expr.Call("Reshape", [x, expr.Vector([dims[0], groups, dims[1] / groups, ..axes])]);
                string moved = Move(grouped, [2, 1, 0, ..spatial.Select(i => i + 1)]);
                image = expr.Call("Reshape", [moved, expr.Vector([dims[1] / groups, groups * dims[0], ..axes])]);
            }
            else image = op.Temporal ? Move(x, 2, 1, 0) : Move(x, [1, 0, ..spatial]);
            string derivative = op.Temporal ? Move(y, 2, 1, 0) : Move(y, [1, 0, ..spatial]);
            string weights = Convolve(layout.WeightWindow!, image, derivative);
            if (layout.Crop)
                weights = expr.Call("Slice", [weights, expr.Vector(new long[spatial.Length]),
                    expr.Vector(layout.WeightShape[2..]), expr.Vector(spatial)]);
            ReturnMoved(weights, op.Temporal ? [2, 0, 1] : [1, 0, ..spatial]);
        }

        void Sum(long[] axes) =>
            expr.Assign(target, "ReduceSum", [y, expr.Vector(axes)], Integer("keepdims", 0));
        string Move(string input, params long[] axes) =>
            expr.Call("Transpose", [input], Vector("perm", axes));
        void ReturnMoved(string input, params long[] axes) =>
            expr.Assign(target, "Transpose", [input], Vector("perm", axes));

        string Convolve(ConvolutionOperation convolution, params string[] operands)
        {
            string result = expr.Call(convolution.Kind.ToString(), operands);
            AddConvolutionAttributes(nodes[^1], convolution);
            return result;
        }
    }
}
