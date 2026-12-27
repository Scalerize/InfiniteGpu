using System;
using System.Collections.Generic;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Desktop.Services.Partitioning;

internal static partial class ShapeInference
{
    private static IEnumerable<(OperatorKey, ShapeRule)> FusionRules()
    {
        const string ort = "com.microsoft";
        foreach (var name in new[] { "Gelu", "BiasGelu", "FastGelu", "BiasSoftmax", "RotaryEmbedding", "QLinearSoftmax" })
            yield return (new(ort, name, 1), SameLayout);
        foreach (var name in new[] { "LayerNormalization", "SkipLayerNormalization", "SimplifiedLayerNormalization",
                     "SkipSimplifiedLayerNormalization" })
            yield return (new(ort, name, 1), Normalization);
        foreach (var name in new[] { "DynamicQuantizeMatMul", "MatMulIntegerToFloat", "FusedMatMul", "FusedGemm" })
            yield return (new(ort, name, 1), FusedMatrix);
        foreach (var name in new[] { "QLinearAdd", "QLinearMul", "QLinearAveragePool", "QLinearGlobalAveragePool", "FusedConv" })
            yield return (new(ort, name, 1), FusedKernel);
        yield return (new(ort, "EmbedLayerNormalization", 1), EmbeddingNormalization);
        yield return (new("", "LayerNormalization", 17), Normalization);
        yield return (new("", "RMSNormalization", 23), Normalization);
        yield return (new("", "GroupNormalization", 18), SameLayout);
        yield return (new("", "RotaryEmbedding", 23), SameLayout);
        yield return (new("", "Swish", 24), SameLayout);
    }

    private static TensorLayout SameLayout(in ShapeCall call, int index, TensorLayout? declaration) =>
        index == 0 ? new(call.Input(0).ElementType, call.Input(0).Dimensions) : throw Invalid();

    private static TensorLayout FusedKernel(in ShapeCall call, int index, TensorLayout? declaration)
    {
        var input = call.Input(0);
        if (index != 0) throw Invalid();
        if (call.Key.Name is "QLinearAdd" or "QLinearMul")
            return new(call.Has(7) ? call.Input(7).ElementType : input.ElementType,
                Broadcast(input.Dimensions, call.Input(3).Dimensions));
        var shape = input.Dimensions;
        if (call.Key.Name == "FusedConv") return new(input.ElementType, Spatial(call.Node, shape, call.Inputs));
        bool last = Flag(call, "channels_last", false);
        if (shape.Length < 3) throw Invalid();
        if (last) shape = [shape[0], shape[^1], .. shape[1..^1]];
        if (call.Key.Name == "QLinearGlobalAveragePool")
        {
            shape = (long[])shape.Clone();
            Array.Fill(shape, 1L, 2, shape.Length - 2);
        }
        else shape = Spatial(call.Node, shape, call.Inputs);
        return new(input.ElementType, last ? [shape[0], .. shape[2..], shape[1]] : shape);
    }

    private static TensorLayout Normalization(in ShapeCall call, int index, TensorLayout? declaration)
    {
        var input = call.Input(0);
        bool skip = call.Key.Name is "SkipLayerNormalization" or "SkipSimplifiedLayerNormalization";
        bool ort = call.Key.Domain == "com.microsoft";
        if (index == 0 || skip && index == 3)
            return new(ort && !skip ? call.Input(1).ElementType : input.ElementType, input.Dimensions);
        if (index is not (1 or 2)) throw Invalid();
        var dims = (long[])input.Dimensions.Clone();
        int axis = Axis(Int(call.Node, "axis", -1), dims.Length);
        Array.Fill(dims, 1L, axis, dims.Length - axis);
        return new(checked((int)Int(call.Node, "stash_type", 1)), dims);
    }

    private static TensorLayout EmbeddingNormalization(in ShapeCall call, int index, TensorLayout? declaration)
    {
        var ids = call.Input(0);
        var word = call.Input(2);
        if (ids.Dimensions is not [var rows, var length] || word.Dimensions is not [_, var width] ||
            call.Input(3).Dimensions is not [_, var positions] || positions != width ||
            call.Input(5).Dimensions is not [var scale] || scale != width ||
            call.Input(6).Dimensions is not [var bias] || bias != width) throw Invalid();
        return index switch
        {
            0 or 2 => new(word.ElementType, [rows, length, width]),
            1 => new(ids.ElementType, [rows]),
            _ => throw Invalid()
        };
    }

    private static TensorLayout FusedMatrix(in ShapeCall call, int index, TensorLayout? declaration)
    {
        static long[] Operand(long[] shape, bool swap, bool batch)
        {
            if (shape.Length < 2 || !swap && !batch) return shape;
            var dims = batch ? (long[])[.. shape[1..^1], shape[0], shape[^1]] : (long[])shape.Clone();
            if (swap) (dims[^1], dims[^2]) = (dims[^2], dims[^1]);
            return dims;
        }
        if (index != 0) throw Invalid();
        var lhs = call.Input(0);
        var rhs = call.Input(1);
        var x = Operand(lhs.Dimensions, Flag(call, "transA", false), Flag(call, "transBatchA", false));
        var y = Operand(rhs.Dimensions, Flag(call, "transB", false), Flag(call, "transBatchB", false));
        var output = MatMul(x, y);
        if (call.Key.Name == "FusedGemm" && (x.Length != 2 || y.Length != 2 ||
                call.Has(2) && !Broadcast(output, call.Input(2).Dimensions).AsSpan().SequenceEqual(output))) throw Invalid();
        return new(call.Key.Name == "MatMulIntegerToFloat" ? call.Input(2).ElementType : lhs.ElementType, output);
    }

    private static (long K, long N) ProjectionSize(ShapeCall call)
    {
        long k = Int(call.Node, "K", 0), n = Int(call.Node, "N", 0);
        long bits = Int(call.Node, "bits", 4), block = Int(call.Node, "block_size", 0);
        var data = call.Input(0);
        if (data.Dimensions.Length < 1 || data.Dimensions[^1] != k || data.ElementType is not (1 or 10 or 16) ||
            k is <= 0 or > int.MaxValue || n is <= 0 or > int.MaxValue || bits is < 2 or > 8 ||
            block is < 16 or > int.MaxValue || (block & (block - 1)) != 0) throw Invalid();
        long groups = (k + block - 1) / block;
        static bool Table(TensorLayout t, long rows, long columns) =>
            t.Dimensions.AsSpan().SequenceEqual([rows, columns]) ||
            t.Dimensions is [var flat] && flat == checked(rows * columns);
        var packed = call.Input(1);
        var scales = call.Input(2);
        if (packed.ElementType != 2 || !packed.Dimensions.AsSpan().SequenceEqual([n, groups, block * bits / 8]) ||
            scales.ElementType != data.ElementType || !Table(scales, n, groups) ||
            call.Has(4) && (call.Input(4) is not { ElementType: 6, Dimensions: [var indices] } || indices != k) ||
            call.Has(5) && (call.Input(5).Dimensions is not [var size] || size != n ||
                call.Input(5).ElementType != data.ElementType)) throw Invalid();
        if (call.Has(3))
        {
            var zero = call.Input(3);
            if (zero.ElementType == 2 ? !Table(zero, n, (groups * bits + 7) / 8) :
                    zero.ElementType != data.ElementType || !Table(zero, n, groups)) throw Invalid();
        }
        return (k, n);
    }

    private static TensorLayout PackedProjection(in ShapeCall call, int index, TensorLayout? declaration)
    {
        if (index != 0) throw Invalid();
        var input = call.Input(0);
        var (_, n) = ProjectionSize(call);
        return new(input.ElementType, [.. input.Dimensions[..^1], n]);
    }

    private static OperatorCost PackedCost(ShapeCall call)
    {
        var (k, n) = ProjectionSize(call);
        // The unfused CPU path can materialize B in FP32. ORT's half fallback also
        // expands A, Y, scales and bias (matmul_nbits.cc, v1.24.4 ComputeBUnpacked).
        var input = call.Input(0);
        long values = TensorLayout.Elements(input.Dimensions);
        long workspace = checked(k * n);
        if (input.ElementType == 10)
            workspace = checked(workspace + values + values / k * n + TensorLayout.Elements(call.Input(2).Dimensions) +
                (call.Has(5) ? n : 0));
        return new(checked(workspace * sizeof(float)), 2d * values * n);
    }
}
