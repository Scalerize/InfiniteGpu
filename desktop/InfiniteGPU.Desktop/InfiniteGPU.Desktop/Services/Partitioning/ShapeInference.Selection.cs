using System;
using System.Collections.Generic;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Desktop.Services.Partitioning;

/// <summary>Data-dependent cardinalities. The lower limit can be zero, even when the
/// input is nonempty. Neither endpoint is written to a dynamic ONNX port.</summary>
internal static partial class ShapeInference
{
    private static IEnumerable<(OperatorKey, ShapeBinding)> SelectionRules()
    {
        yield return (new("", "NonZero", 9), new(NonZero, CoordinateCost, VariableCardinality: true));
        yield return (new("", "NonMaxSuppression", 10), new(SelectedBoxes, DetectionCost, VariableCardinality: true));
        yield return (new("", "Compress", 9), new(FilteredRows, VariableCardinality: true));
        yield return (new("", "Unique", 11), new(DistinctValues, DistinctCost, VariableCardinality: true));
    }

    private static TensorLayout NonZero(in ShapeCall call, int index, TensorLayout? declaration)
    {
        var input = call.Input(0);
        // ORT 1.24 represents a nonzero scalar as a single coordinate.
        int rank = Math.Max(1, input.Dimensions.Length);
        return new TensorLayout(7, [rank, TensorLayout.Elements(input.Dimensions)]).WithMinimum([rank, 0]);
    }

    private static OperatorCost CoordinateCost(ShapeCall call)
    {
        long elements = TensorLayout.Elements(call.Input(0).Dimensions);
        // The CPU kernel buffers coordinates in row-major order, then transposes.
        return new(NonZero(call, 0, null).ByteCount, elements);
    }

    private static (long Count, long Boxes) DetectionBound(ShapeCall call)
    {
        var boxes = call.Input(0);
        var scores = call.Input(1);
        if (boxes.Dimensions is not [long n, long count, 4] || boxes.ElementType != 1 ||
            scores.Dimensions is not [long m, long classes, long size] || scores.ElementType != 1 ||
            n != m || size != count) throw Invalid();
        for (int i = 2; i < call.Inputs.Length; i++)
            if (call.Has(i) && (TensorLayout.Elements(call.Input(i).Dimensions) != 1 ||
                                call.Input(i).ElementType != (i == 2 ? 7 : 1))) throw Invalid();
        long maximum = !call.Has(2) ? 0 : call.Input(2).Integers is [long requested]
            ? Math.Clamp(requested, 0L, count) : count;
        return (checked(n * classes * maximum), maximum == 0 ? 0 : count);
    }

    private static TensorLayout SelectedBoxes(in ShapeCall call, int index, TensorLayout? declaration) =>
        new TensorLayout(7, [DetectionBound(call).Count, 3]).WithMinimum([0, 3]);

    private static OperatorCost DetectionCost(ShapeCall call)
    {
        var (selected, boxes) = DetectionBound(call);
        // Candidates and class-local selections can coexist with a growing vector of index triples.
        return new(checked(64 * boxes + 96 * selected), (double)boxes * selected);
    }

    private static TensorLayout FilteredRows(in ShapeCall call, int index, TensorLayout? declaration)
    {
        var input = call.Input(0);
        var mask = call.Input(1);
        if (mask.ElementType != 9 || mask.Dimensions is not [long length]) throw Invalid();
        if (Attribute(call.Node, "axis") is not { } specified)
            return new TensorLayout(input.ElementType,
                [Math.Min(TensorLayout.Elements(input.Dimensions), length)]).WithMinimum([0]);
        int axis = Axis(specified.I, input.Dimensions.Length);
        long[] shape = (long[])input.Dimensions.Clone();
        shape[axis] = Math.Min(shape[axis], length);
        long[] low = (long[])input.LowerDimensions.Clone();
        low[axis] = 0;
        return new TensorLayout(input.ElementType, shape).WithMinimum(low);
    }

    private static (int Axis, long Width) DistinctAxis(ShapeCall call)
    {
        var input = call.Input(0);
        if (Attribute(call.Node, "axis") is not { } specified)
            return (-1, TensorLayout.Elements(input.Dimensions));
        int axis = Axis(specified.I, input.Dimensions.Length);
        return (axis, input.Dimensions[axis]);
    }

    private static TensorLayout DistinctValues(in ShapeCall call, int index, TensorLayout? declaration)
    {
        var input = call.Input(0);
        var (axis, count) = DistinctAxis(call);
        if (index == 2)
        {
            // Inverse indices cover every original entry, regardless of duplicate values.
            long lower = axis < 0 ? TensorLayout.Elements(input.LowerDimensions) : input.LowerDimensions[axis];
            return new TensorLayout(7, [count]).WithMinimum([lower]);
        }
        if (index > 0) return new TensorLayout(7, [count]).WithMinimum([0]);
        if (axis < 0) return new TensorLayout(input.ElementType, [count]).WithMinimum([0]);
        var low = (long[])input.LowerDimensions.Clone();
        low[axis] = 0;
        return new TensorLayout(input.ElementType, input.Dimensions).WithMinimum(low);
    }

    private static OperatorCost DistinctCost(ShapeCall call)
    {
        var input = call.Input(0);
        var (axis, count) = DistinctAxis(call);
        long size = TensorLayout.Elements(input.Dimensions);
        // ORT reserves temporary index vectors by element count even for whole-axis comparisons.
        // Include ordered map nodes, inverse indices and retained copies of unique slices.
        long workspace = checked(size * 24 + count * 256 + (axis < 0 ? 0 : input.ByteCount * 2));
        return new(workspace, size * Math.Log2(Math.Max(2L, count)));
    }
}
