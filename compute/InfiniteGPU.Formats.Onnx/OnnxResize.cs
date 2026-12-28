using System.Buffers.Binary;
using InfiniteGPU.Compute.Operators;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class OnnxOperations
{
    private static ResizeOperation? Upsample(NodeProto node, long since, int rank, IReadOnlyList<TensorProto?>? parameters)
    {
        if (node.Output is not [{ Length: > 0 }] || rank is < 1 or > 32 ||
            node.Attribute.FirstOrDefault(a => a.Name == "mode")?.S.ToStringUtf8() is not (null or "nearest"))
            return null;
        if (since == 9) return Resize(node, 10, rank, parameters);
        if (since != 7 || node.Input is not [{ Length: > 0 }] || parameters != null ||
            !Accepts(node, "scales", "mode") ||
            node.Attribute.FirstOrDefault(a => a.Name == "scales")?.Floats is not { } factors ||
            factors.Count != rank || !IntegerScales(factors)) return null;
        return new NearestResize(rank, factors.Select(v => (long)v).ToArray(), false, []);
    }

    private static bool IntegerScales(IEnumerable<float> values) =>
        values.All(v => v is 1 or 2 or 4 or 8 or 16);

    private static ResizeOperation? Resize(NodeProto node, long opset, int rank, IReadOnlyList<TensorProto?>? parameters)
    {
        if (rank is < 1 or > 32 || node.Input.Count is < 2 or > 4 || node.Input[0].Length == 0 ||
            parameters == null || parameters.Count != node.Input.Count - 1) return null;
        for (int i = 0; i < parameters.Count; i++)
        {
            string name = node.Input[i + 1];
            if (name.Length == 0 ? parameters[i] != null : parameters[i]?.Name != name) return null;
        }
        bool valid = opset switch
        {
            10 => Accepts(node, "mode") && node.Input.Count == 2,
            < 18 => Accepts(node, "mode", "coordinate_transformation_mode", "nearest_mode"),
            _ => Accepts(node, "mode", "coordinate_transformation_mode", "nearest_mode", "axes",
                "antialias", "keep_aspect_ratio_policy")
        };
        string mode = Text("mode", "nearest");
        if (!valid || mode is not ("nearest" or "linear") || Integer(node, "antialias", 0) != 0 ||
            Text("keep_aspect_ratio_policy", "stretch") != "stretch") return null;
        string coordinate = Text("coordinate_transformation_mode", "half_pixel");
        if (mode == "linear")
        {
            if (opset < 11 || coordinate is not ("half_pixel" or "align_corners") ||
                node.Attribute.Any(a => a.Name == "nearest_mode")) return null;
        }
        else if (opset > 10)
        {
            // With integer replication factors the half-pixel formula never lands
            // at a tie. Asymmetric floor returns the same pixel for each block.
            string rounding = Text("nearest_mode", "round_prefer_floor");
            if (!(coordinate == "asymmetric" && rounding == "floor" ||
                coordinate == "half_pixel" && rounding is "round_prefer_floor" or "round_prefer_ceil")) return null;
        }
        var axes = Vector(node, "axes");
        if (axes.Length == 0 && node.Attribute.Any(a => a.Name == "axes")) return null;
        int length = axes.Length == 0 ? rank : axes.Length;
        if (opset is 11 or 12 && (parameters.Count < 2 || parameters[0] == null || parameters[1] == null)) return null;
        if (opset > 10 && parameters[0] is { } roi)
        {
            if (ResizeFloats(roi, 2 * length) is not { } values) return null;
            for (int i = 0; i < values.Length; i++)
                if (values[i] != (i < length ? 0 : 1)) return null;
        }
        TensorProto? scales = opset == 10 ? parameters[0] : parameters.Count >= 2 ? parameters[1] : null;
        TensorProto? sizes = parameters.Count == 3 ? parameters[2] : null;
        if ((scales == null) == (sizes == null)) return null;
        long[] extents;
        if (scales != null)
        {
            if (ResizeFloats(scales, length) is not { } values ||
                !IntegerScales(values)) return null;
            extents = Array.ConvertAll(values, v => (long)v);
        }
        else
        {
            if (sizes?.DataType != (int)TensorProto.Types.DataType.Int64 ||
                IndexVector(sizes) is not { } fixedSizes || fixedSizes.Length != length) return null;
            extents = fixedSizes;
        }
        try
        {
            return mode == "linear"
                ? new LinearResize(rank, extents, sizes != null, coordinate == "align_corners", axes)
                : new NearestResize(rank, extents, sizes != null, axes);
        }
        catch (InvalidDataException) { return null; }

        string Text(string name, string fallback) =>
            node.Attribute.FirstOrDefault(a => a.Name == name)?.S.ToStringUtf8() ?? fallback;
    }

    private static float[]? ResizeFloats(TensorProto value, int length, bool scalar = false)
    {
        if ((scalar ? value.Dims.Count != 0 : value.Dims.Count != 1 || value.Dims[0] != length) ||
            value.DataType != (int)TensorProto.Types.DataType.Float ||
            value.ExternalData.Count != 0 || value.Segment != null || value.DataLocation == TensorProto.Types.DataLocation.External ||
            value.Int64Data.Count != 0 || value.Int32Data.Count != 0 || value.DoubleData.Count != 0 ||
            value.Uint64Data.Count != 0 || value.StringData.Count != 0) return null;
        if (value.RawData.Length == 0) return value.FloatData.Count == length ? value.FloatData.ToArray() : null;
        if (value.RawData.Length != length * sizeof(float) || value.FloatData.Count != 0) return null;
        var values = new float[length];
        for (int i = 0; i < values.Length; i++)
            values[i] = BinaryPrimitives.ReadSingleLittleEndian(value.RawData.Span[(i * sizeof(float))..]);
        return values;
    }
}
