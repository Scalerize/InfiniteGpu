using System;
using System.Collections.Generic;
using System.Linq;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Desktop.Services.Partitioning;

internal static partial class ShapeInference
{
    private static IEnumerable<(OperatorKey, ShapeBinding)> ResamplingRules()
    {
        yield return (new("", "MaxRoiPool", 1), new(Regions));
        yield return (new("", "RoiAlign", 10), new(Regions, RegionCost));
        yield return (new("", "AffineGrid", 20), new(AffineGrid));
        yield return (new("", "CenterCropPad", 18), new(CenterCrop));
        yield return (new("", "Col2Im", 18), new(ColumnsToImage));
        yield return (new("", "MaxUnpool", 9), new(Unpool));
        yield return (new("", "LpPool", 1), new(SpatialFilter));
        yield return (new("", "GlobalLpPool", 1), new(SpatialFilter));
        yield return (new("", "DeformConv", 19), new(SpatialFilter));
    }

    private static TensorLayout SpatialFilter(in ShapeCall call, int index, TensorLayout? declaration)
    {
        var input = call.Input(0);
        if (input.Dimensions.Length < 3) throw Invalid();
        var output = call.Key.Name == "GlobalLpPool" ? GlobalPool(input.Dimensions) :
            Spatial(call.Node, input.Dimensions, call.Inputs);
        if (call.Key.Name == "DeformConv")
        {
            long groups = Int(call.Node, "offset_group", 1);
            if (groups <= 0 || input.Dimensions[1] % groups != 0) throw Invalid();
            long filters = checked(TensorLayout.Elements(call.Input(1).Dimensions[2..]) * groups);
            CheckPlane(call.Input(2), checked(filters * (output.Length - 2)));
            if (call.Has(4)) CheckPlane(call.Input(4), filters);

            void CheckPlane(TensorLayout plane, long channels)
            {
                if (plane.Dimensions.Length != output.Length || plane.Dimensions[0] != output[0] ||
                    plane.Dimensions[1] != channels ||
                    !plane.Dimensions.AsSpan(2).SequenceEqual(output.AsSpan(2))) throw Invalid();
            }
        }
        return new(input.ElementType, output);
    }

    private static long[] GlobalPool(long[] input) => input.Select((d, i) => i <= 1 ? d : 1L).ToArray();

    private static TensorLayout Regions(in ShapeCall call, int index, TensorLayout? declaration)
    {
        var data = call.Input(0);
        var boxes = call.Input(1).Dimensions;
        bool align = call.Key.Name == "RoiAlign";
        if (data.Dimensions.Length != 4 || boxes.Length != 2 || boxes[1] != (align ? 4 : 5)) throw Invalid();
        long h, w;
        if (align)
        {
            var indices = call.Input(2);
            if (indices.ElementType != 7 || indices.Dimensions is not [long batches] || batches != boxes[0] ||
                call.Input(1).ElementType != data.ElementType ||
                indices.Integers?.Any(id => id < 0 || id >= data.Dimensions[0]) == true) throw Invalid();
            h = Int(call.Node, "output_height", 1);
            w = Int(call.Node, "output_width", 1);
        }
        else
        {
            if (Vector(call.Node, "pooled_shape") is not [long height, long width]) throw Invalid();
            h = height;
            w = width;
        }
        return h > 0 && w > 0 ? new(data.ElementType, [boxes[0], data.Dimensions[1], h, w]) : throw Invalid();
    }

    private static OperatorCost RegionCost(ShapeCall call)
    {
        if (call.PrimaryOutput is not { Dimensions: [long count, long channels, long height, long width] })
            throw Invalid();
        if (count == 0) return default;
        long ratio = Int(call.Node, "sampling_ratio", 0);
        if (ratio < 0) throw Invalid();
        var boxes = call.Input(1);
        long samples = ratio > 0 ? checked(ratio * ratio)
            : boxes.Regions?.Samples(boxes.ElementType, Attribute(call.Node, "spatial_scale")?.F ?? 1, height, width)
                ?? throw new NotSupportedException("Use a fixed RoiAlign sampling ratio for data-dependent regions.");
        // ORT precomputes four int64 offsets and four interpolation coefficients per sample.
        // Count all regions because provider thread pools may process them concurrently.
        long grid = checked(count * height * width * samples);
        return new(checked(grid * (32 + 4 * TensorLayout.Bytes(boxes.ElementType, 1))), grid * (double)channels * 8);
    }

    private static long[] SizeVector(ShapeCall call, int i)
    {
        var size = call.Input(i);
        var values = size.Integers ?? throw Unknown(call.Node);
        if (size.Dimensions is not [long count] || count != values.Length ||
            values.Length > TensorLayout.MaxRank || Array.Exists(values, v => v < 0)) throw Invalid();
        return values;
    }

    private static TensorLayout AffineGrid(in ShapeCall call, int index, TensorLayout? declaration)
    {
        var transform = call.Input(0);
        var size = SizeVector(call, 1);
        int rank = size.Length - 2;
        if (rank is not (2 or 3) || transform.Dimensions is not [long n, long r, long m] ||
            n != size[0] || r != rank || m != rank + 1) throw Invalid();
        return new(transform.ElementType, [n, .. size.AsSpan(2), rank]);
    }

    private static TensorLayout CenterCrop(in ShapeCall call, int index, TensorLayout? declaration)
    {
        var input = call.Input(0);
        var size = SizeVector(call, 1);
        var output = (long[])input.Dimensions.Clone();
        var axes = Vector(call.Node, "axes");
        if ((axes?.Length ?? output.Length) != size.Length) throw Invalid();
        if (axes != null) Normalize(axes, output.Length);
        for (int i = 0; i < size.Length; i++) output[axes == null ? i : Axis(axes[i], output.Length)] = size[i];
        return new(input.ElementType, output);
    }

    private static TensorLayout ColumnsToImage(in ShapeCall call, int index, TensorLayout? declaration)
    {
        var input = call.Input(0);
        var size = SizeVector(call, 1);
        var block = SizeVector(call, 2);
        if (input.Dimensions is not [long n, long channels, long columns] ||
            size.Length < 2 || size.Length > TensorLayout.MaxRank - 2 || size.Length != block.Length)
            throw Invalid();
        long area = TensorLayout.Elements(block);
        if (area <= 0 || channels % area != 0) throw Invalid();
        long[] output = [n, channels / area, .. size];
        var grid = Spatial(call.Node, output, call.Inputs, block);
        if (TensorLayout.Elements(grid[2..]) != columns) throw Invalid();
        return new(input.ElementType, output);
    }

    private static TensorLayout Unpool(in ShapeCall call, int index, TensorLayout? declaration)
    {
        var input = call.Input(0);
        var shape = input.Dimensions;
        int rank = shape.Length - 2;
        var kernel = Vector(call.Node, "kernel_shape") ?? throw Invalid();
        if (rank < 1 || kernel.Length != rank || !shape.AsSpan().SequenceEqual(call.Input(1).Dimensions) ||
            Array.Exists(kernel, value => value < 1)) throw Invalid();
        if (call.Has(2))
        {
            var size = SizeVector(call, 2);
            if (size.Length != shape.Length || size[0] != shape[0] || size[1] != shape[1]) throw Invalid();
            return new(input.ElementType, size);
        }
        var pads = Vector(call.Node, "pads");
        var strides = Vector(call.Node, "strides");
        if (pads != null && pads.Length != 2 * rank || strides != null && strides.Length != rank) throw Invalid();
        var output = (long[])shape.Clone();
        for (int i = 0; i < rank; i++)
        {
            long stride = strides?[i] ?? 1, start = pads?[i] ?? 0, end = pads?[rank + i] ?? 0;
            if (stride <= 0 || start < 0 || end < 0) throw Invalid();
            long extent = checked((shape[i + 2] - 1) * stride + kernel[i] - start - end);
            output[i + 2] = extent >= 0 ? extent : throw Invalid();
        }
        return new(input.ElementType, output);
    }
}
