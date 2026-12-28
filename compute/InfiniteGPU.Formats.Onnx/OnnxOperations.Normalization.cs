using InfiniteGPU.Compute.Operators;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class OnnxOperations
{
    private static PortableOperation? SpatialNorm(NodeProto node, int rank, OperationKind kind)
    {
        if (node.Input.Count != 1 || node.Output[0].Length == 0 || rank is < 1 or > 32) return null;
        switch (kind)
        {
            case OperationKind.LRN when rank == 4 && Accepts(node, "size", "alpha", "beta", "bias"):
                long size = Integer(node, "size", 0);
                float alpha = Float(node, "alpha", 1e-4f), beta = Float(node, "beta", .75f), bias = Float(node, "bias", 1);
                return size is > 0 and <= int.MaxValue && (size & 1) == 1 && alpha >= 0 && beta >= 0 && bias > 0
                    ? new LocalResponseNormalization(size, alpha, beta, bias) : null;
            case OperationKind.LpNormalization when Accepts(node, "axis", "p"):
                long axis = Integer(node, "axis", -1), order = Integer(node, "p", 2);
                return axis >= -rank && axis < rank && order is 1 or 2 ? new LpNormalization(axis, order) : null;
            case OperationKind.MeanVarianceNormalization when Accepts(node, "axes"):
                long[] axes = node.Attribute.Count == 0 ? [0, 2, 3] : Vector(node, "axes");
                if (axes.Length == 0) return null;
                var normalization = new MeanVarianceNormalization(axes);
                return normalization.SupportsRank(rank) ? normalization : null;
            case OperationKind.GlobalLpPool when rank is >= 3 and <= 5 && Accepts(node, "p"):
                long p = Integer(node, "p", 2);
                return p is >= 1 and <= 8 ? new GlobalLpPooling(p) : null;
            default:
                return null;
        }
    }
}
