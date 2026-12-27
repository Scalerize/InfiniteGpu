namespace InfiniteGPU.Contracts.Models;

/// <summary>Interpret named sample axes identically in an import, a plan and an isolated worker.
/// A null axis is fixed, an empty symbol is unknown. A concrete length never identifies a batch.</summary>
public static class TrainingInputAxes
{
    public static bool IsBatch(string? symbol) =>
        symbol is "N" or "B" || symbol?.Contains("batch", StringComparison.OrdinalIgnoreCase) == true;

    public static HashSet<string> SharedNames(IEnumerable<(string Name, string?[] Shape)> declarations,
        bool requireSingleAxis = false)
    {
        var common = new HashSet<string>(StringComparer.Ordinal);
        string? batch = null;
        bool ambiguous = false;
        foreach (var (name, shape) in declarations)
        {
            if (shape.Length != 0 && IsBatch(shape[0]))
            {
                ambiguous |= batch != null && batch != shape[0];
                batch = shape[0];
            }
            else
            {
                common.Add(name);
                ambiguous |= shape.Any(s => s != null && string.IsNullOrWhiteSpace(s));
            }
            for (int i = 1; i < shape.Length; ++i)
                ambiguous |= IsBatch(shape[i]);
        }

        // Old all-rows training jobs can use different symbols on their inputs
        // and targets. The writer still checks that actual row counts match.
        // Replication and a graph split both require a single proven axis.
        if (batch == null) common.Clear();
        else if (ambiguous && (requireSingleAxis || common.Count != 0))
            throw new NotSupportedException("Shared training arguments require an unambiguous leading batch axis.");
        return common;
    }
}
