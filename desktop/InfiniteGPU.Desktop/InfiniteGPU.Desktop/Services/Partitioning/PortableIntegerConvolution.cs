using System;
using System.Collections.Generic;
using System.Linq;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Desktop.Services.Inference;
using Onnx;
using static InfiniteGPU.Desktop.Services.Partitioning.OnnxExpression;

namespace InfiniteGPU.Desktop.Services.Partitioning;

/// <summary>Implement a per-output-channel weight center with scalar-center integer kernels.</summary>
internal static class PortableIntegerConvolution
{
    internal static bool Expand(NodeProto node, LibrarySchema schema, KernelTypes types, KernelPrecision precision,
        GraphNames names, List<NodeProto> nodes)
    {
        if (node.Input is not [var x, var w, var zero, { Length: > 0 } centers] ||
            types.FixedDimensions(centers) is not [long filters] || filters <= 1 ||
            types.FixedDimensions(w) is not { Length: >= 3 and <= 5 } dims) return false;
        int left = types.Resolve(x), right = types.Resolve(w);
        if (left is not (2 or 3) || right is not (2 or 3) ||
            !precision.HasCpu(schema, "T1", (ScalarType)left) || !precision.HasCpu(schema, "T2", (ScalarType)right))
            return false;
        if (types.Resolve(centers) != right || zero.Length > 0 && types.Resolve(zero) != left ||
            dims[0] != filters || dims.Any(n => n is <= 0 or > int.MaxValue))
            throw OnnxFields.Malformed();
        var group = node.Attribute.FirstOrDefault(a => a.Name == "group");
        long groups = group?.I ?? 1;
        if (groups <= 0 || filters % groups != 0 ||
            group != null && group.Type != AttributeProto.Types.AttributeType.Int)
            throw OnnxFields.Malformed();

        // For each output channel m:
        // sum((x-x0)*(w-z[m])) = sum((x-x0)*w) - z[m]*sum(x-x0).
        // Both convolutions keep the original padding, sampling and grouping.
        // Narrowing the offset or switching to floating point would lose information.
        var expr = new OnnxExpression(node.Domain, names, nodes);
        var attributes = node.Attribute.ToArray();
        string Conv(string weights) => expr.Call("ConvInteger", zero.Length == 0 ? [x, weights] : [x, weights, zero],
            attributes);
        string raw = Conv(w);
        bool gather = groups > 1 && groups < filters && filters <= TensorLayout.MaxRank;
        // A single sum broadcasts across all output filters in the common one-group case.
        // Keep the index literal bounded for grouped models with many channels.
        if (groups == 1 || gather) dims[0] = groups;
        string ones = expr.Call("ConstantOfShape", [expr.Vector(dims)],
            Value(new TensorProto { DataType = right, Dims = { 1 }, Int32Data = { 1 } }));
        string sums = Conv(ones);
        if (gather)
        {
            long width = filters / groups;
            var indices = Enumerable.Range(0, (int)filters).Select(i => i / width).ToArray();
            sums = expr.Call("Gather", [sums, expr.Vector(indices)], Integer("axis", 1));
        }
        // [M] becomes [M, 1, ...] and broadcasts over the sample dimension.
        long[] shape = new long[dims.Length - 1];
        Array.Fill(shape, 1L);
        shape[0] = filters;
        string z = expr.Call("Reshape", [expr.Cast(centers, 6), expr.Vector(shape)]);
        string correction = expr.Call("Mul", [sums, z]);
        expr.Assign(node.Output[0], "Sub", [raw, correction]);
        return true;
    }
}
