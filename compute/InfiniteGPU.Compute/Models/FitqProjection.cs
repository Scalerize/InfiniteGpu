using System.Text.Json;

namespace InfiniteGPU.Compute.Models;

/// <summary>ComfyUI FITQ 1.0 uses output-major 16-row tiles, FP16 row scales,
/// signed 32-bit word containers and one sign bit per input channel. Its code
/// is provable from the geometry before reading the in-band format marker.</summary>
internal sealed record FitqProjection(WeightSlice Values, WeightSlice Scales, WeightSlice Signs,
    WeightSlice Marker, FitqCode Code, int Columns)
{
    internal int Rows => checked((int)Scales.Dimensions[0]);
    internal const string Input = "weight_sign_in";
    internal static bool IsInput(string name) => name.EndsWith("." + Input, StringComparison.Ordinal);

    internal static FitqProjection Bind(WeightSlice matrix, Func<string, WeightSlice?> get)
    {
        string prefix = matrix.Name[..^"weight".Length];
        var scales = get(prefix + "weight_scale");
        var signs = get(prefix + Input);
        var marker = get(prefix + "comfy_quant");
        if (matrix.DType != "I32" || matrix.Dimensions is not [> 0 and <= int.MaxValue / 16, > 0 and <= 196608] ||
            matrix.Length != matrix.Dimensions[0] * matrix.Dimensions[1] * sizeof(uint) ||
            scales is not { DType: "F16", Dimensions: [> 0 and <= int.MaxValue] } ||
            scales.Dimensions[0] != matrix.Dimensions[0] * 16 || scales.Length != scales.Dimensions[0] * 2 ||
            signs is not { DType: "I32", Dimensions: [> 0 and <= 2048] } || signs.Length != signs.Dimensions[0] * 4 ||
            marker == null || scales.File != matrix.File || signs.File != matrix.File || marker.File != matrix.File ||
            get(prefix + "weight_sign_out") != null)
            throw Invalid();
        ProjectionMarker.Validate(marker);
        int columns = (int)signs.Dimensions[0] * 32;
        int tileColumns = columns / 16;
        if (matrix.Dimensions[1] % tileColumns != 0) throw Invalid();
        var code = FitqCode.FromWords((int)matrix.Dimensions[1] / tileColumns);
        return new(matrix, scales, signs, marker, code, columns);
    }

    internal (float Unit, int Rotation) Configuration()
    {
        var config = ProjectionMarker.Read(Marker, "fitq");
        if (config.EnumerateObject().Any(p => p.Name is not ("format" or "code" or "unit" or "rot_in" or "rot_out"
                or "full_precision_matrix_mult")) ||
            !config.TryGetProperty("code", out var name) || name.ValueKind != JsonValueKind.String ||
            name.GetString() != Code.Name || !config.TryGetProperty("unit", out var unit) ||
            unit.ValueKind != JsonValueKind.Number || !unit.TryGetSingle(out var gain) ||
            !(gain > 0) || !float.IsFinite(gain) || !config.TryGetProperty("rot_in", out var input) ||
            input.ValueKind != JsonValueKind.Number || !input.TryGetInt32(out int block) ||
            block is < 2 or > 4096 || (block & (block - 1)) != 0 || Columns % block != 0 ||
            !config.TryGetProperty("rot_out", out var output) || output.ValueKind != JsonValueKind.Number ||
            !output.TryGetInt32(out int rotation) || rotation != 1 ||
            config.TryGetProperty("full_precision_matrix_mult", out var full) &&
                full.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw Invalid();
        return (gain, block);
    }

    internal static InvalidDataException Invalid() => new("Incompatible FITQ matrix, calibration or format marker.");
}
