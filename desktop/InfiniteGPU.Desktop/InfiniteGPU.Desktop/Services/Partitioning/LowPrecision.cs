using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using InfiniteGPU.Compute.Operators;
using Onnx;

namespace InfiniteGPU.Desktop.Services.Partitioning;

/// <summary>Storage and conversion rules for low-precision values local to an ONNX stage.
/// The bytes of the signed source, transport types and public graph signature never change.</summary>
internal static class LowPrecision
{
    internal const int ExponentOnly = (int)ScalarType.Float8E8M0;
    internal static bool IsInternal(long type) => type is >= 17 and <= 26;
    internal static bool PackedInteger(int type) => type is 21 or 22 or 25 or 26;

    internal static int QuantizationResult(NodeProto node, int scale, int zero)
    {
        int type = checked((int)(node.Attribute.FirstOrDefault(a => a.Name == "output_dtype")?.I ?? 0));
        if (node.OpType == "DequantizeLinear") return type == 0 ? scale : type;
        if (type != 0 && zero != 0 && zero != type)
            throw new InvalidOperationException("QuantizeLinear output_dtype disagrees with its zero point.");
        return type != 0 ? type : zero != 0 ? zero : 2;
    }

    // CastLike is an ONNX context-dependent function. Its second input supplies only
    // the type. Resolve it from a real definition, never an exporter hint on a missing edge.
    internal static bool TryExpand(NodeProto node, LibrarySchema schema, KernelTypes types,
        GraphNames names, List<NodeProto> nodes)
    {
        if (schema is not { Domain: "", Deprecated: false, WritesState: false, Since: >= 19 } ||
            node.OpType is not ("CastLike" or "DequantizeLinear" or "QuantizeLinear") ||
            node.Input.Count < 2 || node.Output.Count != 1) return false;
        int source = types.Resolve(node.Input[0]), second = types.Resolve(node.Input[1]);
        if (node.OpType == "CastLike")
        {
            if (!IsInternal(source) && !IsInternal(second) || source <= 0 || second <= 0 ||
                !types.IsSource(node.Input[1])) return false;
            Check(node, schema, second);
            var cast = PortableKernels.Cast(node.Domain, node.Input[0], node.Output[0], second);
            // Includes saturate (opset 19) and round_mode (opset 24), including explicit defaults.
            cast.Attribute.Add(node.Attribute);
            nodes.Add(cast);
            return true;
        }

        // E8M0 is a legal scaling tensor in opset 24+, but ORT's Q/DQ kernels take
        // float/half scales. Powers of two, including 2^-127, are exact in FP32.
        if (second != ExponentOnly) return false;
        Check(node, schema, types.Resolve(node.Output[0]));
        if (schema.Since < 24 || !schema.Types[schema.Inputs[1].Type].Contains("tensor(float8e8m0)") ||
            (node.OpType == "DequantizeLinear"
                ? types.Resolve(node.Output[0]) is not (1 or 10)
                : !node.Attribute.Any(a => a.Name == "precision" && a.I == 1)))
            throw new NotSupportedException("An E8M0 scale needs a compatible opset and explicit floating-point precision.");
        var kernel = node.Clone();
        kernel.Input[1] = names.NewCast();
        nodes.Add(PortableKernels.Cast(node.Domain, node.Input[1], kernel.Input[1], 1));
        nodes.Add(kernel);
        return true;
    }

    internal static void Check(NodeProto node, LibrarySchema schema, int target)
    {
        schema.CheckCall(node.Input, node.Output, node.Attribute.Select(a => a.Name));
        foreach (var a in node.Attribute)
        {
            string? type = schema.Attributes.FirstOrDefault(attribute => attribute.Name == a.Name)?.Type;
            bool valid = type switch
            {
                "INT" => a is { Type: AttributeProto.Types.AttributeType.Int, HasI: true, HasS: false } &&
                    (a.Name != "saturate" || a.I is 0 or 1),
                "STRING" when a.Name == "round_mode" =>
                    a is { Type: AttributeProto.Types.AttributeType.String, HasS: true, HasI: false } &&
                    (a.S.Span.SequenceEqual("up"u8) || target == ExponentOnly &&
                        (a.S.Span.SequenceEqual("down"u8) || a.S.Span.SequenceEqual("nearest"u8))),
                _ => false
            };
            if (!valid || a.RefAttrName.Length > 0 || a.HasF || a.T != null || a.G != null || a.SparseTensor != null ||
                a.Tp != null || a.Ints.Count != 0 || a.Floats.Count != 0 || a.Strings.Count != 0 ||
                a.Tensors.Count != 0 || a.Graphs.Count != 0 || a.SparseTensors.Count != 0 || a.TypeProtos.Count != 0)
                throw new InvalidDataException($"Invalid {node.OpType} attribute {a.Name}.");
        }
    }
}
