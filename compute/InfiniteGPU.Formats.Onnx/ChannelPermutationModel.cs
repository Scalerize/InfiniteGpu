using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

/// <summary>Split channels or pixels, reorder them and restore all original leading dimensions.</summary>
internal static class ChannelPermutationModel
{
    internal static void Lower(GraphProto graph, NodeProto node, ChannelRearrangement operation,
        TensorSpec input, TensorSpec output)
    {
        var x = input.Dimensions;
        var y = output.Dimensions;
        long b = operation.Factor;
        bool crd = operation.Order == BlockOrder.Crd;
        long[] shape, axes;
        switch (operation.Kind)
        {
            case OperationKind.DepthToSpace:
                shape = crd ? [-1, y[^3], b, b, x[^2], x[^1]] : [-1, b, b, y[^3], x[^2], x[^1]];
                axes = crd ? [0, 1, 4, 2, 5, 3] : [0, 3, 4, 1, 5, 2];
                break;
            case OperationKind.SpaceToDepth:
                shape = [-1, x[^3], y[^2], b, y[^1], b];
                axes = crd ? [0, 1, 3, 5, 2, 4] : [0, 3, 5, 1, 2, 4];
                break;
            case OperationKind.ChannelShuffle:
                shape = [x[0], b, x[1] / b, -1];
                axes = [0, 2, 1, 3];
                break;
            default:
                throw new InvalidDataException("Unknown channel permutation.");
        }
        string split = node.Name + "_split", reorder = node.Name + "_reorder";
        graph.Node.Add(new NodeProto
        {
            Name = split, OpType = "Reshape", Input = { node.Input[0], Shape(split, shape) }, Output = { split }
        });
        var permutation = new AttributeProto { Name = "perm", Type = AttributeProto.Types.AttributeType.Ints };
        permutation.Ints.AddRange(axes);
        graph.Node.Add(new NodeProto
        {
            Name = reorder, OpType = "Transpose", Input = { split }, Output = { reorder }, Attribute = { permutation }
        });
        node.OpType = "Reshape";
        node.Input[0] = reorder;
        node.Input.Add(Shape(node.Name, y));

        string Shape(string prefix, IReadOnlyList<long> dimensions)
        {
            var value = new TensorProto
            {
                Name = prefix + "_extent", DataType = (int)ScalarType.Int64, Dims = { dimensions.Count }
            };
            value.Int64Data.AddRange(dimensions);
            graph.Initializer.Add(value);
            return value.Name;
        }
    }
}
