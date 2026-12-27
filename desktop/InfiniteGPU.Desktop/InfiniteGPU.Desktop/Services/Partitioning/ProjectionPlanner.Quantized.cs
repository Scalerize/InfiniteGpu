using System;
using System.Collections.Generic;
using System.Linq;
using InfiniteGPU.Compute.Operators;
using Onnx;

namespace InfiniteGPU.Desktop.Services.Partitioning;

internal sealed partial class ProjectionPlanner
{
    // Keep quantization and saturation inside the original operator. Summing
    // partial, already-rounded products would not reproduce the original bytes.
    private Projection? QuantizedColumns(NodeProto node, OperatorSchema schema, Func<int, int, Operand?> resolve)
    {
        bool image = node.OpType != "QLinearMatMul", integer = node.OpType == "ConvInteger";
        int required = integer ? 2 : 8, maximum = integer ? 4 : image ? 9 : 8, weight = integer ? 1 : 3;
        var key = graph.Key(node);
        if (key.Version is < 10 or > 24 || schema.Key.Version != 10 ||
            graph.Shapes.Bind(key) != OperatorShapes.Standard.Bind(key) ||
            node.Input.Count < required || node.Input.Count > maximum ||
            node.Input.Take(required).Any(string.IsNullOrEmpty) || !Attributes(node, image)) return null;

        TensorLayout Input(int slot) => graph[node.Input[slot]].Layout;
        var output = graph[node.Output[0]].Layout;
        var left = Input(0).Dimensions;
        var right = Input(weight).Dimensions;
        if (!IntegerTypes(node, weight, output.ElementType)) return null;

        ProjectionPartition? product = null;
        if (image)
        {
            if (left.Length < 3 || left.Length != right.Length || output.Dimensions.Length != left.Length)
                return null;
        }
        else
        {
            if (left.Length == 0 || right.Length < 2 || left[^1] != right[^2] ||
                !ProjectionPartition.TryResolve(schema, left.Length, right.Length, false, false,
                    ProjectionAxis.Columns, out var matrix) || matrix.OutputRank != output.Dimensions.Length)
                return null;
            product = matrix;
        }
        int weightAxis = product?.WeightAxis ?? 0, outputAxis = product?.OutputAxis ?? 1;
        long width = right[weightAxis];
        if (width is < 2 or > int.MaxValue || output.Dimensions[outputAxis] != width ||
            resolve(weight, weightAxis) is not { Tensor: not null } primary) return null;
        var parts = new List<Operand> { primary };
        bool AddParameter(int slot, int axis)
        {
            if (resolve(slot, axis) is not { } part) return false;
            parts.Add(part);
            return true;
        }

        if (!integer)
        {
            if (!WeightQuantization.TryAxis(image, right, Input(4).Dimensions, Input(5).Dimensions, out int axis))
                return null;
            if (axis >= 0)
            {
                // A single-channel kernel cannot detect unequal convolution
                // centers across ranks. Matrices allow one center per column.
                if (image && !UniformCenters(graph[node.Input[5]])) return null;
                if (!AddParameter(4, axis) || !AddParameter(5, axis)) return null;
            }
            if (node.Input.Count == 9 && node.Input[8].Length != 0 &&
                (Input(8) is not { ElementType: 6, Dimensions: [var size] } || size != width ||
                 !AddParameter(8, 0))) return null;
        }
        var filters = new Projection(node, (int)width, outputAxis, parts.ToArray(), Matrix: product);
        return image ? ConvolutionBands(filters, left, right, resolve) : filters;
    }

    private bool IntegerTypes(NodeProto node, int weightSlot, int result)
    {
        TensorLayout Input(int slot) => graph[node.Input[slot]].Layout;
        bool Scalar(int slot) => Input(slot).Dimensions is [] or [1];
        int x = Input(0).ElementType, w = Input(weightSlot).ElementType;
        if (x is not (2 or 3) || w is not (2 or 3)) return false;
        if (node.OpType == "ConvInteger")
        {
            // The desktop CPU runtime accepts either signedness for each
            // operand. An optional scalar center uses its operand's type.
            for (int i = 2; i < node.Input.Count; i++)
                if (node.Input[i].Length != 0 && (!Scalar(i) || Input(i).ElementType != Input(i - 2).ElementType))
                    return false;
            return result == 6;
        }
        return result == x && result == Input(7).ElementType && (x == 2 || w == 3) &&
            x == Input(2).ElementType && w == Input(5).ElementType &&
            Input(1).ElementType == 1 && Input(4).ElementType == 1 && Input(6).ElementType == 1 &&
            Scalar(1) && Scalar(2) && Scalar(6) && Scalar(7);
    }

    private bool UniformCenters(TensorEdge input)
    {
        if (input.Layout.Dimensions is not [> 1 and <= TensorLayout.MaxMetadataVectorBytes]) return false;
        if (input.Producer == TensorEdge.GraphInput) return input.Layout.UniformByteVector;
        if (input.Dense == null || input.RemoteRuns > 0) return false;
        var data = graph.Weights.Materialize(input.Dense, token);
        var bytes = data.RawData.Span;
        if (bytes.Length == input.Bytes) return bytes.IndexOfAnyExcept(bytes[0]) < 0;
        var values = data.Int32Data;
        if (values.Count != input.Bytes) return false;
        for (int i = 1; i < values.Count; ++i)
            if (values[i] != values[0]) return false;
        return true;
    }

    private static bool Attributes(NodeProto node, bool image)
    {
        if (!image) return node.Attribute.Count == 0;
        var seen = new HashSet<string>();
        foreach (var attribute in node.Attribute)
        {
            if (!seen.Add(attribute.Name) || attribute.RefAttrName.Length != 0) return false;
            AttributeProto.Types.AttributeType? expected = attribute.Name switch
            {
                "group" => AttributeProto.Types.AttributeType.Int,
                "strides" or "dilations" or "kernel_shape" or "pads" => AttributeProto.Types.AttributeType.Ints,
                "auto_pad" => AttributeProto.Types.AttributeType.String,
                _ => null
            };
            if (attribute.Type != expected) return false;
        }
        return true;
    }
}
