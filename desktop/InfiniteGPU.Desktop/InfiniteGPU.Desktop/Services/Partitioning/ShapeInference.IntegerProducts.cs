using System.Collections.Generic;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Desktop.Services.Partitioning;

internal static partial class ShapeInference
{
    internal static IEnumerable<(OperatorKey, ShapeBinding)> IntegerProducts()
    {
        yield return (new("", "QLinearMatMul", 10), new(QuantizedMatrix, QuantizedMatrixCost));
        var convolution = new ShapeBinding(IntegerConvolution, IntegerConvolutionCost);
        yield return (new("", "QLinearConv", 10), convolution);
        yield return (new("", "ConvInteger", 10), convolution);
    }

    private static OperatorCost QuantizedMatrixCost(ShapeCall call)
    {
        var output = call.PrimaryOutput ?? QuantizedMatrix(call, 0, null);
        long elements = TensorLayout.Elements(output.Dimensions);
        long k = call.Input(0).Dimensions[^1];
        // An unfused path may keep a full int32 accumulator alongside the
        // quantized result. Reserve separate storage for packed operands.
        long workspace = checked(elements * sizeof(int) + call.Input(0).ByteCount + call.Input(3).ByteCount);
        return new(workspace, 2d * elements * k);
    }

    private static OperatorCost IntegerConvolutionCost(ShapeCall call)
    {
        var output = call.PrimaryOutput ?? IntegerConvolution(call, 0, null);
        bool quantized = call.Key.Name == "QLinearConv";
        var weights = call.Input(quantized ? 3 : 1);
        long elements = TensorLayout.Elements(output.Dimensions);
        long k = TensorLayout.Elements(weights.Dimensions[1..]);
        // Each group consumes K bytes for one output pixel. Keep this term
        // even for a single output filter: a channel cut cannot shrink K.
        long positions = TensorLayout.Elements(output.Dimensions[2..]);
        long groups = Int(call.Node, "group", 1);
        long lowered = checked(output.Dimensions[0] * groups * positions * k);
        long accumulators = quantized ? checked(elements * sizeof(int)) : 0;
        long workspace = checked(lowered + call.Input(0).ByteCount + weights.ByteCount + accumulators);
        return new(workspace, 2d * elements * k);
    }
}
