using System.Collections.Immutable;

namespace InfiniteGPU.Formats.PyTorch;

/// <summary>Logical alignment lowers to a permutation and insertions of unit dimensions.</summary>
public sealed record DimensionAlignment(DimensionNames Result, ImmutableArray<long> Permutation,
    ImmutableArray<int> Insertions)
{
    public static DimensionAlignment To(DimensionNames source, ReadOnlySpan<string?> order, int? ellipsis = null)
    {
        if (order.Length > DimensionNames.MaximumRank || order.Contains(null) || source.Labels.Contains(null))
            throw Invalid();
        var target = order.ToArray();
        if (ellipsis is int gap)
        {
            if ((uint)gap > (uint)order.Length) throw Invalid();
            var additional = source.Labels.Where(name => !target.Contains(name)).ToArray();
            target = [.. order[..gap], .. additional, .. order[gap..]];
        }
        return Build(source, new(target), reorder: true);
    }

    public static DimensionAlignment[] Together(IReadOnlyList<DimensionNames> inputs)
    {
        if (inputs.Count is < 1 or > 64) throw Invalid();
        var longest = inputs[0];
        foreach (var input in inputs)
            if (input.Rank > longest.Rank) longest = input;
        return [.. inputs.Select(input => Build(input, longest, reorder: false))];
    }

    private static DimensionAlignment Build(DimensionNames source, DimensionNames target, bool reorder)
    {
        var axes = ImmutableArray.CreateBuilder<long>(source.Rank);
        var insert = ImmutableArray.CreateBuilder<int>();
        var dimensions = source.Shape.IsEmpty ? [] : new long[target.Rank];
        for (int i = 0; i < target.Rank; ++i)
        {
            int index;
            if (target.Labels[i] is { } name) index = source.Labels.IndexOf(name);
            else
            {
                index = i + source.Rank - target.Rank;
                if (index >= 0 && source.Labels[index] != null) index = -1;
            }
            if (index < 0)
            {
                insert.Add(i);
                if (dimensions.Length != 0) dimensions[i] = 1;
                continue;
            }
            if (!reorder && index != axes.Count) throw Invalid();
            axes.Add(index);
            if (dimensions.Length != 0) dimensions[i] = source.Shape[index];
        }
        if (axes.Count != source.Rank) throw Invalid();
        return new(new(target.Labels.AsSpan(), dimensions), axes.MoveToImmutable(), insert.ToImmutable());
    }

    private static InvalidDataException Invalid() => new("Incompatible named alignment.");
}
