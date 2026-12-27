using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Hub;

/// <summary>One source module with two low-rank factors. Never derive a coefficient
/// or trust a projection order from a filename or an adapter's display name.</summary>
internal sealed record LowRankFactors(string Name, string A, string B, string? Alpha, int Rank, int Input, int Output)
{
    private static readonly (string A, string B)[] Formats =
    [
        (".lora_A.weight", ".lora_B.weight"),
        (".lora.down.weight", ".lora.up.weight"),
        (".lora_down.weight", ".lora_up.weight")
    ];

    internal static LowRankFactors[] Read(WeightSlice[] weights, string prefix, string? scaling, double? alpha)
    {
        if (weights.Length is < 2 or > 3 * 4096) throw Invalid();
        var remaining = new Dictionary<string, WeightSlice>(StringComparer.Ordinal);
        foreach (var item in weights)
            if (!item.Name.StartsWith(prefix, StringComparison.Ordinal) || !remaining.TryAdd(item.Name, item) ||
                item.DType is not ("F32" or "F16" or "BF16") || item.Ggml.HasValue || item.SourceLayout != null)
                throw Invalid();

        var factors = new List<LowRankFactors>();
        foreach (var a in weights)
        {
            var format = Formats.FirstOrDefault(pair => a.Name.EndsWith(pair.A, StringComparison.Ordinal));
            if (format.A == null) continue;
            string source = a.Name[..^format.A.Length];
            if (source.Length <= prefix.Length || !ProjectionMapping.Layer(source[prefix.Length..]) ||
                !remaining.Remove(a.Name) || !remaining.Remove(source + format.B, out var b) ||
                a.Dimensions is not [>= 1 and <= 4096, >= 1 and <= int.MaxValue / sizeof(float)] ||
                b.Dimensions is not [>= 1 and <= int.MaxValue, > 0] || b.Dimensions[1] != a.Dimensions[0])
                throw Invalid();
            if (remaining.Remove(source + ".alpha", out var scalar) &&
                (scalar.Dimensions is not ([] or [1]) || scaling == "baked")) throw Invalid();
            factors.Add(new(source[prefix.Length..], a.Name[..^7], b.Name[..^7], scalar?.Name,
                (int)a.Dimensions[0], (int)a.Dimensions[1], (int)b.Dimensions[0]));
        }
        if (remaining.Count != 0 || factors.Count is < 1 or > 4096 ||
            scaling == "alphaOverRank" && alpha.HasValue != factors.Any(f => f.Alpha == null))
            throw Invalid();
        return factors.OrderBy(f => f.Name, StringComparer.Ordinal).ToArray();
    }

    private static InvalidDataException Invalid() =>
        new("Expected one compatible pair of low-rank factors and an unambiguous scaling rule per projection.");
}
