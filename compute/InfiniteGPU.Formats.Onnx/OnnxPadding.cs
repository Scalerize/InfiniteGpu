using System.Buffers.Binary;
using InfiniteGPU.Compute.Operators;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class OnnxOperations
{
    private static TensorPadding? CenterCropPad(NodeProto node, int rank, ReadOnlySpan<long> shape,
        TensorProto? target)
    {
        if (rank is < 1 or > 32 || shape.Length != rank ||
            node.Input is not [{ Length: > 0 }, { Length: > 0 }] || node.Output is not [{ Length: > 0 }] ||
            target == null || target.Name != node.Input[1] || !Accepts(node, "axes") ||
            IndexVector(target) is not { } extents) return null;
        long[]? axes = node.Attribute.Count == 0 ? null : Vector(node, "axes");
        return ExpandPadding(rank, extents, axes, BorderMode.Constant, 0, shape);
    }

    private static TensorPadding? Padding(NodeProto node, long opset, int rank, IReadOnlyList<TensorProto?>? parameters)
    {
        if (rank is < 1 or > 32 || node.Input.Count == 0 || node.Input[0].Length == 0 ||
            !(opset < 11 ? Accepts(node, "pads", "value", "mode") : Accepts(node, "mode"))) return null;
        BorderMode? mode = node.Attribute.FirstOrDefault(a => a.Name == "mode")?.S.ToStringUtf8() switch
        {
            null or "constant" => BorderMode.Constant,
            "edge" => BorderMode.Edge,
            "reflect" => BorderMode.Reflect,
            "wrap" when opset >= 19 => BorderMode.Wrap,
            _ => null
        };
        if (!mode.HasValue) return null;
        long[] source;
        long[]? axes = null;
        float value = 0;
        if (opset < 11)
        {
            if (node.Input.Count != 1 || parameters != null ||
                mode != BorderMode.Constant && node.Attribute.Any(a => a.Name == "value")) return null;
            source = Vector(node, "pads");
            value = Float(node, "value", 0);
        }
        else
        {
            if (node.Input.Count < 2 || node.Input.Count > (opset >= 18 ? 4 : 3) ||
                parameters == null || parameters.Count != node.Input.Count - 1) return null;
            for (int i = 0; i < parameters.Count; ++i)
            {
                string name = node.Input[i + 1];
                if (name.Length == 0 ? parameters[i] != null : parameters[i]?.Name != name) return null;
            }
            if (parameters[0] is not { DataType: (int)TensorProto.Types.DataType.Int64 } pads ||
                IndexVector(pads, 64) is not { } counts) return null;
            source = counts;
            if (parameters.Count > 1 && parameters[1] is { } scalar)
            {
                if (mode != BorderMode.Constant || PaddingValue(scalar) is not float constant) return null;
                value = constant;
            }
            if (parameters.Count > 2 && parameters[2] is { } indices)
            {
                axes = IndexVector(indices);
                if (axes == null) return null;
            }
        }
        return ExpandPadding(rank, source, axes, mode.Value, value);
    }

    private static TensorPadding? ExpandPadding(int rank, long[] source, long[]? axes, BorderMode mode,
        float value, ReadOnlySpan<long> shape = default)
    {
        int length = axes?.Length ?? rank;
        if (source.Length != (shape.IsEmpty ? length * 2 : length)) return null;
        var result = new long[rank * 2];
        uint seen = 0;
        for (int i = 0; i < length; ++i)
        {
            long axis = axes == null ? i : axes[i];
            if (axis < -rank || axis >= rank) return null;
            int position = (int)(axis < 0 ? axis + rank : axis);
            uint bit = 1u << position;
            if ((seen & bit) != 0) return null;
            seen |= bit;
            if (shape.IsEmpty)
            {
                result[position] = source[i];
                result[position + rank] = source[i + length];
                continue;
            }

            // Division towards zero assigns an odd extra element to the end for padding and cropping.
            if (source[i] is < 1 or > int.MaxValue || shape[position] is < 1 or > int.MaxValue) return null;
            long delta = source[i] - shape[position];
            result[position] = delta / 2;
            result[position + rank] = delta - delta / 2;
        }
        try { return new TensorPadding(result, mode, value); }
        catch (InvalidDataException) { return null; }
    }

    private static float? PaddingValue(TensorProto tensor)
    {
        if (tensor.DataType != (int)TensorProto.Types.DataType.Float || tensor.Dims.Count != 0 ||
            tensor.ExternalData.Count != 0 || tensor.Segment != null || tensor.DataLocation == TensorProto.Types.DataLocation.External ||
            tensor.Int32Data.Count != 0 || tensor.Int64Data.Count != 0 || tensor.Uint64Data.Count != 0 ||
            tensor.DoubleData.Count != 0 || tensor.StringData.Count != 0) return null;
        if (tensor.RawData.Length == 0) return tensor.FloatData.Count == 1 ? tensor.FloatData[0] : null;
        return tensor.RawData.Length == sizeof(float) && tensor.FloatData.Count == 0
            ? BinaryPrimitives.ReadSingleLittleEndian(tensor.RawData.Span) : null;
    }
}
