using System.Collections.Generic;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Desktop.Services.Inference;
using Onnx;

namespace InfiniteGPU.Desktop.Services.Partitioning;

internal static class PortablePowers
{
    internal static bool Expand(NodeProto node, LibrarySchema schema, KernelTypes types, KernelPrecision precision,
        GraphNames names, List<NodeProto> nodes)
    {
        if (types.Resolve(node.Input[1]) != 13 || types.Resolve(node.Input[0]) is not (1 or 11) ||
            precision.HasCpu(schema, "T1", ScalarType.UInt64) ||
            !precision.HasCpu(schema, "T1", ScalarType.Float64)) return false;
        if (node.Attribute.Count != 0) throw OnnxFields.Malformed();
        string x = node.Input[0], y = node.Input[1];
        var expr = new OnnxExpression(node.Domain, names, nodes);
        // Keep the floating magnitude on the same binary64 exponent path as std::pow.
        // The low bit must be recovered separately: adjacent uint64 values above 2^53
        // can round to the same double but have opposite effects on a negative base.
        string magnitude = expr.Call("Pow", [expr.Call("Abs", [x]), expr.Cast(y, 11)]);
        string two = expr.Constant(new TensorProto { DataType = 7, Int64Data = { 2 } });
        string odd = expr.Cast(expr.Call("Mod", [expr.Cast(y, 7), two]), 9);
        string one = expr.Constant(types.Resolve(x) == 1
            ? new TensorProto { DataType = 1, FloatData = { 1f } }
            : new TensorProto { DataType = 11, DoubleData = { 1d } });
        string zero = expr.Call("Sub", [one, one]);
        // Reciprocal distinguishes signed zeros. Less alone handles negative infinity.
        // Select +/-1 first, since some Where kernels add zero to a selected -0.
        string signBit = expr.Call("Or", [expr.Call("Less", [x, zero]),
            expr.Call("Less", [expr.Call("Div", [one, x]), zero])]);
        string negative = expr.Call("And", [odd, signBit]);
        string factor = expr.Call("Where", [negative, expr.Call("Neg", [one]), one]);
        expr.Assign(node.Output[0], "Mul", [factor, magnitude]);
        return true;
    }
}
