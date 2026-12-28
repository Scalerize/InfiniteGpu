namespace InfiniteGPU.Compute.Models;

/// <summary>Translate named Keras variables following the Transformers TensorFlow checkpoint convention.
/// Resolve wrapper scopes from the hierarchy only. No layer classes, repository IDs or serialized model config.</summary>
internal static class KerasWeights
{
    internal static WeightSlice[] Bind(List<WeightSlice> items, long bytes, ISet<string>? expected)
    {
        var unresolved = expected == null ? null : new HashSet<string>(expected, StringComparer.Ordinal);
        var aliases = expected == null ? null : IndexAliases(expected);
        var names = new HashSet<string>(StringComparer.Ordinal);
        var result = new WeightSlice[items.Count];
        int index = 0;
        long previous = -1;
        foreach (var item in items.OrderBy(w => w.Offset))
        {
            string path = item.Name;
            if (path.StartsWith("model_weights/", StringComparison.Ordinal)) path = path["model_weights/".Length..];
            if (unresolved != null && !unresolved.Remove(path) && !unresolved.Remove(path[(path.IndexOf('/') + 1)..]) &&
                (!aliases!.TryGetValue(path, out string? key) || key == null || !unresolved.Remove(key)))
                throw Hdf5Fields.Invalid();
            var tensor = Convert(item, path, previous);
            TensorSource.Validate(tensor, bytes);
            if (!names.Add(tensor.Name)) throw Hdf5Fields.Invalid();
            result[index++] = tensor;
            previous = TensorSource.End(tensor);
        }
        if (unresolved is { Count: > 0 }) throw Hdf5Fields.Invalid();
        return result;
    }

    // Transformers can index the original variable and then omit its leading scope from a shard.
    // A shortened name may identify only one original variable.
    private static Dictionary<string, string?> IndexAliases(ISet<string> expected)
    {
        var aliases = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (string key in expected)
        {
            int slash = key.IndexOf('/');
            if (slash < 1 || key.Contains("model.", StringComparison.Ordinal)) continue;
            string alias = key[(slash + 1)..];
            if (!aliases.TryAdd(alias, key)) aliases[alias] = null;
        }
        return aliases;
    }

    private static WeightSlice Convert(WeightSlice tensor, string path, long previous)
    {
        if (path.EndsWith(":0", StringComparison.Ordinal)) path = path[..^2];
        string[] fields = path.Split('/');
        int start = 0;
        if (fields.Length >= 4 && (fields[0] == fields[2] || fields[1] == fields[2] ||
            fields[1].StartsWith("tf_", StringComparison.Ordinal))) start = 2;
        else if (fields.Length >= 3 && (fields[0] == fields[1] || fields[0].StartsWith("tf_", StringComparison.Ordinal)))
            start = 1;
        for (int i = start; i < fields.Length; i++)
        {
            string key = fields[i];
            int separator = key.LastIndexOf("___", StringComparison.Ordinal);
            if (separator >= 0) key = key[(separator + 3)..];
            fields[i] = key.Replace("_._", ".", StringComparison.Ordinal);
        }

        string role = fields[^1];
        if (role.Length == 0 || role.All(char.IsAsciiDigit)) throw Hdf5Fields.Invalid();
        bool kernel = role is "kernel" or "pointwise_kernel" or "depthwise_kernel";
        fields[^1] = role switch
        {
            "kernel" or "embeddings" or "gamma" => "weight",
            "pointwise_kernel" => "pointwise.weight",
            "depthwise_kernel" => "depthwise.weight",
            "beta" => "bias",
            "moving_mean" => "running_mean",
            "moving_variance" => "running_var",
            _ => role
        };
        if (role == "bias" && tensor.Dimensions is [1, var size]) tensor = tensor with { Dimensions = [size] };
        if (role == "depthwise_kernel")
        {
            // Keras stores [spatial..., input, multiplier]. Each output corresponds to one
            // input channel, with the multiplier varying fastest, before the usual transpose.
            var shape = tensor.Dimensions;
            if (shape.Length < 3 || shape[^1] < 1 || shape[^2] < 1 || shape[^2] > long.MaxValue / shape[^1])
                throw Hdf5Fields.Invalid();
            tensor = tensor with { Dimensions = [.. shape.AsSpan(0, shape.Length - 2), 1, shape[^2] * shape[^1]] };
        }
        string name = string.Join(".", fields, start, fields.Length - start);
        if (name.StartsWith('.') || name.EndsWith('.') || name.Contains("..", StringComparison.Ordinal))
            throw Hdf5Fields.Invalid();
        return TensorSource.Bind(tensor, name, kernel, previous);
    }
}
