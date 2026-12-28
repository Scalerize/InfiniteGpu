using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Linq;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Contracts.Models;
using global::Onnx;

namespace InfiniteGPU.Formats.Onnx.Graph;

internal static partial class ShapeInference
{
    // One catalog for admission, feature negotiation and the versioned shape dispatcher.
    internal static readonly (OperatorKey Key, ShapeBinding Kernel)[] NumericKernels =
        [.. NumericRules(), .. ResamplingRules(), .. EstimatorRules(), .. SelectionRules()];

    internal static readonly FrozenSet<string> NumericNames = NumericKernels
        .Select(item => item.Key.Name).ToFrozenSet(StringComparer.Ordinal);

    internal static readonly FrozenSet<string> EstimatorNames = NumericKernels
        .Where(item => item.Key.Domain == "ai.onnx.ml").Select(item => item.Key.Name)
        .ToFrozenSet(StringComparer.Ordinal);

    private static IEnumerable<(OperatorKey, ShapeBinding)> NumericRules()
    {
        foreach (var (name, version) in new (string, int)[]
        {
            ("BitwiseNot", 18), ("Celu", 12), ("Hardmax", 1),
            ("LpNormalization", 1), ("MeanVarianceNormalization", 1), ("Mish", 18),
            ("Scatter", 9), ("Shrink", 9), ("TensorScatter", 24),
            ("ThresholdedRelu", 10)
        }) yield return (new("", name, version), new(SameLayout));

        foreach (string name in new[] { "BitwiseAnd", "BitwiseOr", "BitwiseXor", "BitShift", "PRelu" })
            yield return (new("", name, name switch { "PRelu" => 1, "BitShift" => 11, _ => 18 }), new(BinaryNumeric));

        yield return (new("", "ReverseSequence", 10), new(ReverseSequence));
        yield return (new("", "BitCast", 26), new(Reinterpret));
        yield return (new("", "CumProd", 26), new(Cumulative));
        yield return (new("", "CumSum", 11), new(Cumulative));
        yield return (new("", "Det", 11), new(Determinant));
        yield return (new("", "BatchNormalization", 1), new(BatchStatistics));
        yield return (new("", "TfIdfVectorizer", 9), new(TextFeatures));
        yield return (new("", "EyeLike", 9), new(GenerateTensor));
        yield return (new("", "Bernoulli", 15), new(GenerateTensor));
        yield return (new("", "Multinomial", 7), new(GenerateTensor));
        foreach (string name in new[] { "RandomNormal", "RandomNormalLike", "RandomUniform", "RandomUniformLike" })
            yield return (new("", name, 1), new(GenerateTensor));
        foreach (string name in new[] { "BlackmanWindow", "HammingWindow", "HannWindow", "MelWeightMatrix" })
            yield return (new("", name, 17), new(SpectrumWeights));
    }

    private static TensorLayout ReverseSequence(in ShapeCall call, int index, TensorLayout? declaration)
    {
        var data = call.Input(0);
        var lengths = call.Input(1);
        long batch = Int(call.Node, "batch_axis", 1), time = Int(call.Node, "time_axis", 0);
        if (index != 0 || call.Inputs.Length != 2 || data.Dimensions.Length < 2 ||
            batch is not (0 or 1) || time != 1 - batch || lengths.ElementType != 7 ||
            lengths.Dimensions is not [var count] || count != data.Dimensions[batch]) throw Invalid();
        if (lengths.Integers is { } known)
            foreach (long value in known)
                if (value < 0 || value > data.Dimensions[time]) throw Invalid();
        return new(data.ElementType, data.Dimensions);
    }

    private static TensorLayout Reinterpret(in ShapeCall call, int index, TensorLayout? declaration)
    {
        var input = call.Input(0);
        if (index != 0 || call.Inputs.Length != 1 || call.Node.Attribute is not
            [{ Name: "to", Type: AttributeProto.Types.AttributeType.Int, HasI: true } target]) throw Invalid();
        int type = checked((int)target.I);
        if (!KernelProfileDto.CanTransfer(type) || !KernelProfileDto.CanTransfer(input.ElementType) ||
            type == 9 && input.ElementType != 9 || TensorLayout.Bytes(type, 1) != TensorLayout.Bytes(input.ElementType, 1))
            throw Invalid();
        // Reinterpretation preserves the storage width, never the numerical value or an axis proof.
        return new(type, input.Dimensions);
    }

    private static TensorLayout Cumulative(in ShapeCall call, int index, TensorLayout? declaration)
    {
        var data = call.Input(0);
        var axis = call.Input(1);
        if (index != 0 || call.Inputs.Length != 2 || data.Dimensions.Length == 0 ||
            axis.ElementType is not (6 or 7) || axis.Dimensions is not ([] or [1]) ||
            call.Node.OpType == "CumProd" && axis.Dimensions.Length != 0 ||
            Int(call.Node, "exclusive", 0) is not (0 or 1) || Int(call.Node, "reverse", 0) is not (0 or 1))
            throw Invalid();
        if (axis.Integers is [long dimension]) _ = Axis(dimension, data.Dimensions.Length);
        return new(data.ElementType, data.Dimensions);
    }

    private static TensorLayout ScatterElements(in ShapeCall call, int index, TensorLayout? declaration)
    {
        var data = call.Input(0);
        var indices = call.Input(1);
        var updates = call.Input(2);
        var shape = data.Dimensions;
        if (index != 0 || data.ElementType != updates.ElementType || indices.ElementType is not (6 or 7) ||
            shape.Length == 0 || shape.Length != indices.Dimensions.Length ||
            !indices.Dimensions.AsSpan().SequenceEqual(updates.Dimensions)) throw Invalid();
        int axis = Axis(Int(call.Node, "axis", 0), shape.Length);
        for (int i = 0; i < shape.Length; i++)
            if (i != axis && updates.Dimensions[i] > shape[i]) throw Invalid();
        return new(data.ElementType, shape);
    }

    private static TensorLayout BinaryNumeric(in ShapeCall call, int index, TensorLayout? declaration)
    {
        var input = call.Input(0);
        var slope = call.Input(1);
        if (input.ElementType != slope.ElementType) throw Invalid();
        var result = Broadcast(input.Dimensions, slope.Dimensions);
        if (call.Key.Name == "PRelu" && !input.Dimensions.AsSpan().SequenceEqual(result)) throw Invalid();
        return new(input.ElementType, result);
    }

    private static TensorLayout Determinant(in ShapeCall call, int index, TensorLayout? declaration)
    {
        var x = call.Input(0);
        var dims = x.Dimensions;
        if (dims.Length < 2 || dims[^1] != dims[^2]) throw Invalid();
        return new(x.ElementType, dims[..^2]);
    }

    private static TensorLayout BatchStatistics(in ShapeCall call, int index, TensorLayout? declaration)
    {
        if (index == 0) return SameLayout(in call, index, declaration);
        var statistic = call.Input(index is 1 or 3 ? 3 : 4);
        return new(statistic.ElementType, statistic.Dimensions);
    }

    private static TensorLayout TextFeatures(in ShapeCall call, int index, TensorLayout? declaration)
    {
        var data = call.Input(0).Dimensions;
        var ids = Attribute(call.Node, "ngram_indexes")?.Ints;
        if (data.Length is < 1 or > 2 || ids is not { Count: > 0 } || Attribute(call.Node, "pool_strings") != null)
            throw Invalid();
        long width = 0;
        foreach (long column in ids)
        {
            if (column < 0) throw Invalid();
            width = Math.Max(width, checked(column + 1));
        }
        return new(1, data.Length == 2 ? [data[0], width] : [width]);
    }

    private static TensorLayout GenerateTensor(in ShapeCall call, int index, TensorLayout? declaration)
    {
        int type = checked((int)Int(call.Node, "dtype", 0));
        if (!call.Has(0))
            return new(type == 0 ? 1 : type, Vector(call.Node, "shape") ?? throw Invalid());
        var input = call.Input(0);
        if (call.Key.Name == "Multinomial")
        {
            long count = Int(call.Node, "sample_size", 1);
            if (input.Dimensions.Length != 2 || count <= 0 || type is not (0 or 6 or 7)) throw Invalid();
            return new(type == 0 ? 6 : type, [input.Dimensions[0], count]);
        }
        if (call.Key.Name == "EyeLike" && input.Dimensions.Length != 2) throw Invalid();
        return new(type == 0 ? input.ElementType : type, input.Dimensions);
    }

    private static long PositiveScalar(ShapeCall call, int i)
    {
        var input = call.Input(i);
        if (input.Dimensions.Length != 0) throw Invalid();
        if (input.Integers is not [long value]) throw Unknown(call.Node);
        return value > 0 ? value : throw Invalid();
    }

    private static TensorLayout SpectrumWeights(in ShapeCall call, int index, TensorLayout? declaration)
    {
        int type = checked((int)Int(call.Node, "output_datatype", 1));
        long size = PositiveScalar(call, 0);
        return new(type, call.Key.Name == "MelWeightMatrix" ? [PositiveScalar(call, 1) / 2 + 1, size] : [size]);
    }

    private static int QuantizationType(NodeProto node, TensorLayout?[] inputs) =>
        LowPrecision.QuantizationResult(node, Required(inputs, 1).ElementType,
            inputs.Length > 2 ? inputs[2]?.ElementType ?? 0 : 0);
}
