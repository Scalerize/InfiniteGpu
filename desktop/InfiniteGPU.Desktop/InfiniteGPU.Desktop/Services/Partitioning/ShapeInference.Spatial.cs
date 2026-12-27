using System;
using Onnx;

namespace InfiniteGPU.Desktop.Services.Partitioning;

internal static partial class ShapeInference
{
    private static TensorLayout GridSample(in ShapeCall call, int index, TensorLayout? declaration)
    {
        var input = call.Input(0);
        var data = input.Dimensions;
        var grid = call.Input(1).Dimensions;
        if (data.Length < 3 || grid.Length != data.Length || grid[0] != data[0] || grid[^1] != data.Length - 2)
            throw Invalid();
        return new(input.ElementType, [data[0], data[1], .. grid.AsSpan(1, grid.Length - 2)]);
    }

    private static TensorLayout SpaceDepth(in ShapeCall call, int index, TensorLayout? declaration)
    {
        var input = call.Input(0);
        var shape = input.Dimensions;
        long block = Int(call.Node, "blocksize", 0);
        if (shape.Length != 4 || block <= 0) throw Invalid();
        checked
        {
            long channels = block * block;
            if (call.Node.OpType == "DepthToSpace")
            {
                if (shape[1] % channels != 0) throw Invalid();
                return new(input.ElementType, [shape[0], shape[1] / channels, shape[2] * block, shape[3] * block]);
            }
            if (shape[2] % block != 0 || shape[3] % block != 0) throw Invalid();
            return new(input.ElementType, [shape[0], shape[1] * channels, shape[2] / block, shape[3] / block]);
        }
    }

    private static TensorLayout QuantizedMatrix(in ShapeCall call, int index, TensorLayout? declaration) =>
        new(call.Input(7).ElementType, MatMul(call.Input(0).Dimensions, call.Input(3).Dimensions));

    private static TensorLayout IntegerConvolution(in ShapeCall call, int index, TensorLayout? declaration) =>
        new(call.Node.OpType == "QLinearConv" ? call.Input(7).ElementType : 6,
            Spatial(call.Node, call.Input(0).Dimensions, call.Inputs));

    private static TensorLayout TransposedConvolution(in ShapeCall call, int index, TensorLayout? declaration) =>
        new(call.Input(0).ElementType, Spatial(call.Node, call.Input(0).Dimensions, call.Inputs));

    private static long[] Spatial(NodeProto node, long[] input, TensorLayout?[] inputs, long[]? block = null)
    {
        bool transpose = node.OpType == "ConvTranspose";
        long[]? weights = node.OpType switch
        {
            "Conv" or "ConvTranspose" or "ConvInteger" or "FusedConv" or "DeformConv" => Required(inputs, 1).Dimensions,
            "QLinearConv" => Required(inputs, 3).Dimensions,
            _ => null
        };
        int rank = input.Length - 2;
        if (rank <= 0 || weights != null && weights.Length != input.Length) throw Invalid();
        long[] kernel = block ?? Vector(node, "kernel_shape") ?? weights?[2..] ?? throw Invalid();
        var strides = Vector(node, "strides");
        var pads = Vector(node, "pads");
        var dilation = Vector(node, "dilations");
        var output = transpose ? Vector(node, "output_shape") : null;
        var extra = transpose ? Vector(node, "output_padding") : null;
        string? padding = Attribute(node, "auto_pad")?.S.ToStringUtf8();
        bool same = padding is "SAME_UPPER" or "SAME_LOWER";
        if (kernel.Length != rank || strides != null && strides.Length != rank ||
            dilation != null && dilation.Length != rank || pads != null && pads.Length != 2 * rank ||
            extra != null && extra.Length != rank || output != null && output.Length != rank ||
            !same && padding is not (null or "" or "VALID" or "NOTSET")) throw Invalid();
        var shape = (long[])input.Clone();
        if (weights != null)
        {
            long group = Int(node, "group", 1);
            if (group <= 0 || !weights.AsSpan(2).SequenceEqual(kernel)) throw Invalid();
            long expected = transpose ? weights[0] : checked(weights[1] * group);
            shape[1] = transpose ? checked(weights[1] * group) : weights[0];
            if (input[1] != expected || input[1] % group != 0 || shape[1] % group != 0) throw Invalid();
        }

        checked
        {
            for (int i = 0; i < rank; i++)
            {
                long n = input[i + 2], stride = strides?[i] ?? 1, step = dilation?[i] ?? 1;
                long begin = pads?[i] ?? 0, end = pads?[i + rank] ?? 0;
                if (stride <= 0 || step <= 0 || kernel[i] <= 0 || begin < 0 || end < 0) throw Invalid();
                long effective = (kernel[i] - 1) * step + 1;
                if (transpose)
                {
                    long added = extra?[i] ?? 0;
                    if (added < 0 || added >= Math.Max(stride, step)) throw Invalid();
                    long raw = (n - 1) * stride + added + effective;
                    long size = output?[i] ?? (same ? raw - Math.Max(0, effective - stride) : raw - begin - end);
                    // An explicit output_shape determines the extent even when padding would be negative.
                    if (size <= 0 || output == null && size > raw) throw Invalid();
                    shape[i + 2] = size;
                }
                else if (same) shape[i + 2] = (n + stride - 1) / stride;
                else
                {
                    long extent = n + begin + end - effective;
                    if (extent < 0) throw Invalid();
                    bool ceil = Int(node, "ceil_mode", 0) == 1;
                    long size = 1 + (extent + (ceil ? stride - 1 : 0)) / stride;
                    if (ceil && (size - 1) * stride >= n + begin) size--;
                    shape[i + 2] = size;
                }
            }
        }
        return shape;
    }
}
