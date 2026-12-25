using System.Text.Json;

namespace InfiniteGPU.Compute.Models;

/// <summary>Resolve the conventional joined linear weights to the existing decoder roles.
/// A combined source is never advertised alongside its constituent rows.</summary>
internal static class JoinedProjections
{
    private readonly record struct Source(string Root, string Suffix, bool Attention)
    {
        internal string[] Names => Attention
            ? [Root + "q_proj." + Suffix, Root + "k_proj." + Suffix, Root + "v_proj." + Suffix]
            : [Root + "gate_proj." + Suffix, Root + "up_proj." + Suffix];

        internal ProjectionRange[] Parts(long rows, long query)
        {
            var names = Names;
            return Attention ? ProjectionRange.Attention(rows, query, names[0], names[1], names[2])
                : ProjectionRange.FeedForward(rows, names[0], names[1]);
        }
    }

    private static Source? Match(string name)
    {
        const string prefix = "model.layers.";
        if (!name.StartsWith(prefix, StringComparison.Ordinal)) return null;
        int split = name.IndexOf('.', prefix.Length);
        if (split <= prefix.Length || name.AsSpan(prefix.Length, split - prefix.Length).ContainsAnyExceptInRange('0', '9'))
            return null;
        var path = name.AsSpan(split + 1);
        int suffix = path.LastIndexOf('.');
        if (suffix < 1 || path[(suffix + 1)..] is not ("weight" or "bias" or "scales" or "biases")) return null;
        bool qkv = path[..suffix] is "self_attn.qkv_proj";
        if (!qkv && path[..suffix] is not "mlp.gate_up_proj") return null;
        string stem = qkv ? "self_attn." : "mlp.";
        return new(name[..(split + 1 + stem.Length)], name[(name.LastIndexOf('.') + 1)..], qkv);
    }

    internal static void ExpandIndex(Dictionary<string, string> files)
    {
        foreach (var (name, file) in files.Where(p => Match(p.Key) != null).ToArray())
        {
            var source = Match(name)!.Value;
            files.Remove(name);
            foreach (string part in source.Names)
                if (!files.TryAdd(part, file)) throw new InvalidDataException("Ambiguous projection in shard index.");
        }
    }

    internal static WeightSlice[] Expand(WeightSlice[] weights, int? queryWidth = null,
        JsonElement? description = null)
    {
        if (!weights.Any(w => Match(w.Name) != null)) return weights;
        var entries = weights.ToDictionary(w => w.Name, StringComparer.Ordinal);
        Expand(entries, queryWidth, description);
        return entries.Values.ToArray();
    }

    internal static void ExpandLocal(Dictionary<string, WeightSlice> entries, string directory, int maxBytes)
    {
        if (!entries.Values.Any(w => BlockMatrixIndex.PackedRow(w) && Match(w.Name) != null))
        {
            Expand(entries);
            return;
        }
        // Only a packed output projection needs the quantization metadata to resolve
        // its true input width. Model names are not used to infer the bit count.
        var config = new FileInfo(Path.Combine(directory, "config.json"));
        if (!config.Exists || config.Length < 2 || config.Length > maxBytes ||
            (config.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("A packed projection needs a bounded quantization description.");
        using var stream = config.OpenRead();
        using var doc = JsonDocument.Parse(stream);
        Expand(entries, description: doc.RootElement);
    }

    internal static void Expand(Dictionary<string, WeightSlice> entries, long? queryWidth = null,
        JsonElement? description = null)
    {
        foreach (var original in entries.Values.Where(w => Match(w.Name) != null).ToArray())
        {
            var source = Match(original.Name)!.Value;
            var dims = original.Dimensions;
            if (original.SourceLayout != null || original.Ggml != null ||
                original.DType is not ("F32" or "F16" or "BF16" or "U32" or "U8") ||
                dims.Length != (source.Suffix == "bias" ? 1 : 2))
                throw new NotSupportedException(TensorProgram.Incomplete);

            // The input width of the output projection equals the sum of the query heads.
            // K and V can have fewer heads. Splitting into thirds would corrupt GQA models.
            long query = queryWidth.GetValueOrDefault();
            if (source.Attention && !queryWidth.HasValue)
            {
                if (!entries.TryGetValue(source.Root + "o_proj.weight", out var output) ||
                    output.Dimensions is not [_, var columns]) throw new InvalidDataException(TensorProgram.Incomplete);
                query = BlockMatrixIndex.PackedRow(output)
                    ? GroupedPacking.ReadRows(description ?? throw new InvalidDataException(TensorProgram.Missing),
                        output, entries).Logical.Dimensions[1] : columns;
            }
            entries.Remove(original.Name);
            foreach (var part in source.Parts(dims[0], query))
            {
                var (offset, length, shape) = part.Slice(original.Offset, original.Length, dims);
                var actual = original with { Name = part.Name, Offset = offset, Length = length, Dimensions = shape,
                    PackingModule = original.DType == "U32" ? original.Name[..^".weight".Length] : null,
                    PreviousPayloadEnd = part.Start == 0 ? original.PreviousPayloadEnd : offset };
                if (!entries.TryAdd(actual.Name, actual))
                    throw new InvalidDataException("Overlapping packed and separate projections.");
            }
        }
    }
}
