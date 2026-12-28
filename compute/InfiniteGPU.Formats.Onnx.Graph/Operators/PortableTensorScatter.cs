using System.Collections.Generic;
using global::Onnx;
using Dimension = global::Onnx.TensorShapeProto.Types.Dimension;

namespace InfiniteGPU.Formats.Onnx.Graph;

internal static class PortableTensorScatter
{
    internal static bool Expand(NodeProto node, KernelTypes types, GraphNames names, List<NodeProto> nodes)
    {
        string cache = node.Input[0], update = node.Input[1];
        if (types.Shape(cache) is not { Dim: var past } || types.Shape(update) is not { Dim: var current })
            return false;
        int rank = past.Count;
        if (rank > TensorLayout.MaxRank || current.Count != rank) throw OnnxFields.Malformed();
        var operation = OnnxOperations.ReadCache(node, rank) ?? throw OnnxFields.Malformed();
        int axis = operation.Axis;
        for (int i = 0; i < rank; ++i)
            if (i != axis && !KernelTypes.SameExtent(past[i], current[i])) return false;
        if (operation.Positioned && (types.Resolve(node.Input[2]) != 7 ||
            types.Shape(node.Input[2])?.Dim is not [var rows] || !KernelTypes.SameExtent(past[0], rows))) return false;
        if (!Extent(past[axis], out long length) || !Extent(current[axis], out long count)) return false;
        if (count > length) throw OnnxFields.Malformed();

        CacheExpression.Emit(node, operation, rank, length, count, names, nodes);
        return true;
    }

    private static bool Extent(Dimension d, out long value)
    {
        value = d.DimValue;
        return d.ValueCase == Dimension.ValueOneofCase.DimValue && value is > 0 and <= int.MaxValue;
    }
}
