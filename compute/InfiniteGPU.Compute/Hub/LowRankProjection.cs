using InfiniteGPU.Compute.Models;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Compute.Hub;

/// <summary>Row views into low-rank projections. A fused source may feed several
/// modules without copying its input factor or allocating the full update.</summary>
public sealed record LowRankProjection(string Target, string A, string B, string? Alpha, int Rank,
    int Input, int Output, int First, bool Swap)
{
    // The logical target may occupy a window within a single physical
    // projection. First indexes B, TargetFirst indexes the base projection.
    public int TargetFirst { get; init; }
    public int TargetRows { get; init; } = Output;

    internal const string Component = "transformer.adapter";
    private const string FirstRole = "transformer.", SecondRole = "transformer_2.";
    private const string Factors = "adapter.";

    internal static bool IsFactor(string key) => key.StartsWith(FirstRole + Factors, StringComparison.Ordinal) ||
        key.StartsWith(SecondRole + Factors, StringComparison.Ordinal);
    internal static string Store(string source) =>
        (source.StartsWith(SecondRole, StringComparison.Ordinal) ? SecondRole : FirstRole) + Factors + source;

    public static IReadOnlyDictionary<string, LowRankProjection> Bind(IReadOnlyCollection<WeightSlice> tensors,
        PipelineAdapter? adapter, bool directPixels = false, string role = "transformer")
    {
        if (role is not ("transformer" or "transformer_2")) throw new InvalidDataException("Unknown denoiser role.");
        if (adapter == null && !directPixels && !tensors.Any(w => IsFactor(w.Name)))
            return new Dictionary<string, LowRankProjection>(StringComparer.Ordinal);
        if ((adapter == null) != directPixels)
            throw new InvalidDataException("A video adapter and its signed settings must be staged together.");
        adapter?.Validate();
        var all = Match(tensors, adapter?.Scaling ?? "baked", adapter?.Alpha, directPixels);
        string prefix = role + ".";
        return all.Where(pair => pair.Key.StartsWith(prefix, StringComparison.Ordinal))
            .ToDictionary(pair => pair.Key[prefix.Length..], pair => pair.Value, StringComparer.Ordinal);
    }

    // The schema verifies the actual model operations independently of the
    // request's scale. Both experts have identical, separately checked shapes.
    internal static HashSet<string>? Targets(IReadOnlyCollection<WeightSlice> tensors)
    {
        if (!tensors.Any(t => IsFactor(t.Name))) return null;
        return Match(tensors, null, null, false).Values
            .Select(t => FirstRole + t.Target + ".weight").ToHashSet(StringComparer.Ordinal);
    }

    private static Dictionary<string, LowRankProjection> Match(IReadOnlyCollection<WeightSlice> tensors,
        string? scaling, double? alpha, bool directPixels)
    {
        var mapped = new Dictionary<string, LowRankProjection>(StringComparer.Ordinal);
        var factors = tensors.Where(w => IsFactor(w.Name)).Select(w =>
        {
            string key = w.Name[(w.Name.IndexOf('.') + 1)..];
            if (Store(key[Factors.Length..]) != w.Name) throw Invalid();
            return w with { Name = key };
        }).ToArray();
        var modules = new ProjectionDirectory(tensors);
        foreach (var source in LowRankFactors.Read(factors, Factors, scaling, alpha))
        {
            string name = source.Name;
            bool first = name.StartsWith(FirstRole, StringComparison.Ordinal);
            bool second = name.StartsWith(SecondRole, StringComparison.Ordinal);
            if (modules.HasExperts && !first && !second || second && !modules.HasExperts)
                throw new InvalidDataException("Select the target denoiser explicitly for a multi-expert pipeline.");
            string prefix = second ? SecondRole : FirstRole;
            if (first || second) name = name[prefix.Length..];
            var pair = source with { Name = ProjectionDirectory.Local(name) };
            var plan = modules.Resolve(prefix, pair, directPixels);
            int start = 0;
            foreach (string target in plan.Targets)
            {
                var window = modules.Destination(prefix, target);
                bool swap = (plan.Chunks != null) != window.Reverse;
                if (window.Input != pair.Input || window.Rows > pair.Output - start ||
                    swap && window.Rows % 2 != 0 || !mapped.TryAdd(prefix + target,
                        new(window.Target, pair.A, pair.B, pair.Alpha, pair.Rank, pair.Input, window.Rows, start, swap)
                        { TargetFirst = window.First, TargetRows = window.Total })) throw Invalid();
                start += window.Rows;
            }
            if (start != pair.Output) throw Invalid();
        }
        // A full QKV pair cannot also supply one of its constituent windows.
        foreach (var group in mapped.GroupBy(pair => (pair.Key.StartsWith(SecondRole, StringComparison.Ordinal),
                     pair.Value.Target)))
        {
            int end = 0;
            foreach (var (_, projection) in group.OrderBy(pair => pair.Value.TargetFirst))
            {
                if (projection.TargetFirst < end) throw Invalid();
                end = checked(projection.TargetFirst + projection.Output);
            }
        }
        return mapped;
    }

    private static InvalidDataException Invalid() =>
        new("This low-rank projection does not fit the selected transformer.");
}
