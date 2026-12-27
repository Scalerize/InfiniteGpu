namespace InfiniteGPU.Compute.Models;

// Storage conventions of Comfy-Kitchen 17b0307fc0b02a16389321313943fe06114c36ab.
// A row has exactly one weight layout. The U8 marker is tensor payload, so only
// workers may parse it. Inspection validates shapes without reading any payload.
internal enum ProjectionEncoding { Dense, Float8, Int8, SixBit, TensorCore, Fitq }

internal sealed record CalibratedProjection(WeightSlice Values, WeightSlice Scales, WeightSlice Gain,
    WeightSlice? Marker, int Columns, int GroupSize)
{
    internal int Rows => checked((int)Values.Dimensions[0]);
    internal bool TensorCore => Values.DType == "U8";

    internal static bool IsScale(string key) => AmaLayout.IsIndex(key) || FitqProjection.IsInput(key) ||
        key.EndsWith(".cublas_scale", StringComparison.Ordinal) ||
        key.EndsWith(".weight_s_rel", StringComparison.Ordinal);

    internal static bool IsSide(string key) => AmaLayout.IsSide(key) || IsScale(key) ||
        key.EndsWith(".cublas_global", StringComparison.Ordinal) || key.EndsWith(".weight_s_channel", StringComparison.Ordinal);

    // Standard NVFP4 uses row-major scales and the low nibble first. Give
    // cuBLAS-oriented side tensors distinct local names so a missing layout
    // cannot silently trigger the row-major decoder.
    internal static string Name(string source, ProjectionEncoding encoding)
    {
        if (encoding != ProjectionEncoding.TensorCore) return source;
        if (source.EndsWith(".weight_scale", StringComparison.Ordinal))
            return source[..^".weight_scale".Length] + ".cublas_scale";
        if (source.EndsWith(".weight_scale_2", StringComparison.Ordinal))
            return source[..^".weight_scale_2".Length] + ".cublas_global";
        return source;
    }

    internal static CalibratedProjection Bind(WeightSlice weight, Func<string, WeightSlice?> lookup)
    {
        if (!weight.Name.EndsWith(".weight", StringComparison.Ordinal) ||
            weight.Dimensions is not [> 0 and <= int.MaxValue, > 0 and <= 65536] ||
            weight.Length != weight.Dimensions[0] * weight.Dimensions[1])
            throw new InvalidDataException("A packed projection has invalid dimensions.");
        string name = weight.Name[..^"weight".Length];
        int rows = (int)weight.Dimensions[0], bytes = (int)weight.Dimensions[1];
        var marker = lookup(name + "comfy_quant");
        if (marker != null) ProjectionMarker.Validate(marker);
        bool fp4 = weight.DType == "U8";
        var scale = lookup(name + (fp4 ? "cublas_scale" : "weight_s_rel"));
        var gain = lookup(name + (fp4 ? "cublas_global" : "weight_s_channel"));
        if (scale is not { DType: "F8_E4M3", Dimensions: [> 0 and <= int.MaxValue, > 0 and <= 8192] } ||
            scale.Length != scale.Dimensions[0] * scale.Dimensions[1] || gain is not { DType: "F32" })
            throw new InvalidDataException("A packed projection requires both scales.");
        int groups = (int)scale.Dimensions[1];
        if (fp4)
        {
            if (bytes % 8 != 0 || scale.Dimensions[0] != (rows + 127L) / 128 * 128 ||
                groups != (bytes + 31) / 32 * 4 || gain.Dimensions is not ([] or [1]) || gain.Length != 4)
                throw new InvalidDataException("Invalid 128x4 NVFP4 scale blocks.");
            return new(weight, scale, gain, marker, bytes * 2, 16);
        }
        int columns = bytes * 4 / 3;
        if (weight.DType != "I8" || bytes % 24 != 0 || marker == null ||
            scale.Dimensions[0] != rows || columns % (groups * 16) != 0 ||
            gain.Dimensions is not [var channels] || channels != rows || gain.Length != rows * 4L)
            throw new InvalidDataException("Invalid six-bit planes or channel scales.");
        return new(weight, scale, gain, marker, columns, columns / groups);
    }

    internal static Dictionary<string, WeightSlice> Logical(IReadOnlyCollection<WeightSlice> source)
    {
        var index = source.ToDictionary(t => t.Name, StringComparer.Ordinal);
        foreach (var item in source)
        {
            if (item.DType is not ("U8" or "I8" or "I32") || !item.Name.EndsWith(".weight", StringComparison.Ordinal)) continue;
            if (!item.Name.StartsWith("transformer.", StringComparison.Ordinal))
                throw new NotSupportedException("Packed projections are outside the selected component.");
            if (item.DType == "I32")
            {
                var packed = FitqProjection.Bind(item, k => index.GetValueOrDefault(k));
                index.Remove(packed.Scales.Name);
                index.Remove(packed.Signs.Name);
                index.Remove(packed.Marker.Name);
                index[item.Name] = new(item.Name, "", 0, checked((long)packed.Rows * packed.Columns * 4),
                    "F32", [packed.Rows, packed.Columns]);
                continue;
            }
            if (index.ContainsKey(item.Name[..^"weight".Length] + AmaLayout.Index))
            {
                var flat = AmaProjection.Bind(item, k => index.GetValueOrDefault(k));
                index.Remove(flat.Lookup.Name);
                index.Remove(flat.Index.Name);
                index.Remove(flat.Words.Name);
                if (flat.Padding != null) index.Remove(flat.Padding.Name);
                index[item.Name] = new(item.Name, "", 0, checked(flat.Layout.Count * 4), "F32", item.Dimensions);
                continue;
            }
            var layout = Bind(item, k => index.GetValueOrDefault(k));
            index.Remove(layout.Scales.Name);
            index.Remove(layout.Gain.Name);
            if (layout.Marker != null) index.Remove(layout.Marker.Name);
            index[item.Name] = new(item.Name, "", 0, checked((long)layout.Rows * layout.Columns * 4), "F32",
                [layout.Rows, layout.Columns]);
        }
        if (index.Keys.Any(IsSide)) throw new InvalidDataException("Unpaired calibration scales.");
        return index;
    }
}
