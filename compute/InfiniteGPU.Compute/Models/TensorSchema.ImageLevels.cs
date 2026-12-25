using System.Text.Json;

namespace InfiniteGPU.Compute.Models;

public sealed partial class TensorSchema
{
    // A standalone encoder may carry default out_indices for use by a future downstream
    // model. Only an explicit backbone export asks us to return multiple feature maps.
    private bool FeatureBackbone => _config.TryGetProperty("architectures", out var roles) &&
        roles.ValueKind == JsonValueKind.Array && roles.EnumerateArray().Any(role => role.ValueKind == JsonValueKind.String &&
            role.GetString()!.EndsWith("Backbone", StringComparison.Ordinal));

    private int[] ImageLevels(int layers) => ImageLevels(layers, out _);

    private int[] ImageLevels(int layers, out string[] names)
    {
        static string Name(JsonElement item) => item.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(item.GetString())
            ? item.GetString()! : throw new NotSupportedException(TensorProgram.Incomplete);
        names = _config.TryGetProperty("stage_names", out var stages) && stages.ValueKind == JsonValueKind.Array
            ? stages.EnumerateArray().Select(Name).ToArray() : ["stem", .. Enumerable.Range(1, layers).Select(i => $"stage{i}")];
        if (names.Length != layers + 1 || names.Distinct(StringComparer.Ordinal).Count() != names.Length)
            throw new NotSupportedException(TensorProgram.Incomplete);
        int[]? levels = null;
        if (_config.TryGetProperty("out_indices", out var list) && list.ValueKind != JsonValueKind.Null)
        {
            if (list.ValueKind != JsonValueKind.Array) throw new NotSupportedException(TensorProgram.Incomplete);
            levels = list.EnumerateArray().Select(i => i.ValueKind == JsonValueKind.Number && i.TryGetInt32(out int n)
                ? n < 0 ? checked(layers + 1 + n) : n : throw new NotSupportedException(TensorProgram.Incomplete)).ToArray();
        }
        if (_config.TryGetProperty("out_features", out var requested) && requested.ValueKind != JsonValueKind.Null)
        {
            if (requested.ValueKind != JsonValueKind.Array) throw new NotSupportedException(TensorProgram.Incomplete);
            var stageNames = names;
            var indices = requested.EnumerateArray().Select(item => Array.IndexOf(stageNames, Name(item))).ToArray();
            if (levels != null && !levels.AsSpan().SequenceEqual(indices)) throw new NotSupportedException(TensorProgram.Incomplete);
            levels = indices;
        }
        if (levels == null) return [layers];
        if (levels.Length == 0) throw new NotSupportedException(TensorProgram.Incomplete);
        int last = -1;
        foreach (int i in levels)
        {
            if (i <= last || i > layers) throw new NotSupportedException(TensorProgram.Incomplete);
            last = i;
        }
        return levels;
    }

    private bool ImageOption(string name, bool fallback)
    {
        if (!_config.TryGetProperty(name, out var item) || item.ValueKind == JsonValueKind.Null) return fallback;
        return item.ValueKind is JsonValueKind.True or JsonValueKind.False ? item.GetBoolean() :
            throw new NotSupportedException(TensorProgram.Incomplete);
    }

    private (int Height, int Width) ImageDimensions(string field, int height, int width)
    {
        if (!_config.TryGetProperty(field, out var size)) return (height, width);
        if (size.ValueKind == JsonValueKind.Number && size.TryGetInt32(out int n) && n > 0) return (n, n);
        if (size.ValueKind == JsonValueKind.Array && size.GetArrayLength() == 2 &&
            size[0].ValueKind == JsonValueKind.Number && size[1].ValueKind == JsonValueKind.Number &&
            size[0].TryGetInt32(out height) && size[1].TryGetInt32(out width) && width > 0 && height > 0) return (height, width);
        throw new NotSupportedException(TensorProgram.Incomplete);
    }
}
