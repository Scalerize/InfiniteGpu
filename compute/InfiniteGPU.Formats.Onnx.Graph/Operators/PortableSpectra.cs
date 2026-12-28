using System.Collections.Generic;
using InfiniteGPU.Compute.Operators;
using global::Onnx;

namespace InfiniteGPU.Formats.Onnx.Graph;

internal static class PortableSpectra
{
    internal static bool Expand(NodeProto node, LibrarySchema schema, KernelTypes types, KernelPrecision precision,
        GraphNames names, List<NodeProto> nodes, long version)
    {
        if (types.Resolve(node.Input[0]) is not (1 or 10 or 11 or 16) ||
            !precision.HasCpu(schema, "T1", ScalarType.Float64)) return false;
        string input = node.Input[0];
        var shape = types.Shape(input);
        int? rank = shape?.Dim.Count ?? types.FixedDimensions(input)?.Length;
        long? components = shape?.Dim.Count == 3 ? shape.Dim[2].DimValue : null;
        return new SpectralExpression(node, types.Resolve, new(node.Domain, names, nodes), version,
            rank, components).Expand();
    }
}
