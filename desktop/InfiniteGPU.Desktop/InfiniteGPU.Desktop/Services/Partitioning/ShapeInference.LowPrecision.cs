using System;
using System.Collections.Generic;
using System.Linq;
using InfiniteGPU.Compute.Operators;
using Onnx;

namespace InfiniteGPU.Desktop.Services.Partitioning;

internal static partial class ShapeInference
{
    internal static IEnumerable<(OperatorKey, ShapeBinding)> LowPrecisionKernels()
    {
        foreach (string op in new[] { "Cast", "CastLike", "QuantizeLinear", "DequantizeLinear" })
            yield return (new("", op, 1), new(Conversion, ConversionCost));
    }

    private static TensorLayout Conversion(in ShapeCall call, int index, TensorLayout? declaration)
    {
        var result = Output(call.Node, call.Inputs, index, declaration);
        var source = call.Input(0);
        if (!LowPrecision.IsInternal(result.ElementType) &&
            !call.Inputs.Any(x => x.HasValue && LowPrecision.IsInternal(x.Value.ElementType))) return result;

        var schema = LibrarySchemas.Standard.Onnx(call.Key) ?? throw Invalid();
        if (index != 0 || schema.Deprecated) throw Invalid();
        LowPrecision.Check(call.Node, schema, result.ElementType);
        for (int i = 0; i < call.Inputs.Length; ++i)
            if (call.Has(i)) ValidateConversionType(schema, schema.Inputs[i], call.Input(i).ElementType);
        ValidateConversionType(schema, schema.Outputs[0], result.ElementType);
        if (call.Key.Name is "QuantizeLinear" or "DequantizeLinear")
        {
            var quantized = call.Key.Name == "QuantizeLinear" ? result : source;
            if (call.Has(2) && call.Input(2).ElementType != quantized.ElementType) throw Invalid();
            QuantizationAxis(call.Node, source.Dimensions, call.Input(1).Dimensions,
                call.Has(2) ? call.Input(2).Dimensions : null);
        }
        return result;
    }

    internal static void ValidateConversionType(LibrarySchema schema, SchemaPort port, int type)
    {
        string scalar = (ScalarType)type switch
        {
            ScalarType.Float32 => "float",
            ScalarType.Float64 => "double",
            _ => ((ScalarType)type).ToString().ToLowerInvariant()
        };
        if (!schema.Types.TryGetValue(port.Type, out var types) || !types.Contains($"tensor({scalar})"))
            throw new NotSupportedException($"This ONNX schema version cannot use {scalar} on the specified operand.");
    }

    // Both the original call and a decomposed call must prove identical scale
    // geometry before broadcast can make an otherwise invalid shape appear legal.
    internal static int? QuantizationAxis(NodeProto node, long[]? shape, long[] scale, long[]? zero)
    {
        long block = Int(node, "block_size", 0);
        static bool Scalar(long[] dimensions) => dimensions is [] or [1];
        if (block < 0) throw Invalid();
        if (block == 0 && Scalar(scale))
        {
            if (zero != null && !Scalar(zero)) throw Invalid();
            return null;
        }
        if (shape == null || zero != null && !scale.AsSpan().SequenceEqual(zero)) throw Invalid();
        int axis = Axis(Int(node, "axis", 1), shape.Length);
        if (block == 0)
        {
            if (scale.Length != 1 || scale[0] != shape[axis]) throw Invalid();
            return axis;
        }
        if (scale.Length != shape.Length || block > int.MaxValue) throw Invalid();
        for (int i = 0; i < shape.Length; ++i)
            if (shape[i] < 0 || scale[i] != (i == axis ? checked(shape[i] + block - 1) / block : shape[i]))
                throw Invalid();
        return axis;
    }

    // ORT CPU Windows x64 can allocate these scratch tensors in addition to the live
    // input and output. See cast_op.cc (CastMLFloat16ThroughFloatTensor) and
    // quantize_linear.cc (DEFINE_COMPUTE_LOOP_FP16_TO_SUB_BYTE) in v1.32.0.
    private static OperatorCost ConversionCost(ShapeCall call)
    {
        var source = call.Input(0);
        if (call.PrimaryOutput is not { } target ||
            !LowPrecision.IsInternal(source.ElementType) && !LowPrecision.IsInternal(target.ElementType)) return default;
        long count = TensorLayout.Elements(source.Dimensions);
        int width = source.ElementType != 10 ? 0 : call.Key.Name switch
        {
            "Cast" or "CastLike" when target.ElementType is >= 17 and <= 20 or LowPrecision.ExponentOnly => sizeof(float),
            "QuantizeLinear" when LowPrecision.PackedInteger(target.ElementType) => sizeof(byte),
            _ => 0
        };
        return new(checked(count * width), count);
    }
}
