namespace InfiniteGPU.Compute.Hub;

/// <summary>One repeated group of named modules in an exported state dictionary.
/// The forward mapping serves checkpoint import. Enumerating its active indices
/// lets adapters reverse flattened spellings without guessing dot boundaries.</summary>
internal sealed record IndexedModules(string Source, string Target, IReadOnlyDictionary<string, string> Members)
{
    internal string? Translate(string name)
    {
        if (Index(name, Source) is not { } index ||
            !Members.TryGetValue(name[(Source.Length + index.Length)..], out var local)) return null;
        return Target + index + local;
    }

    internal IEnumerable<KeyValuePair<string, string>> At(IReadOnlySet<string> modules)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string module in modules)
        {
            if (Index(module, Target) is not { } index || !seen.Add(index)) continue;
            foreach (var (raw, local) in Members)
                yield return new(Source + index + raw, Target + index + local);
        }
    }

    // Include the trailing separator in the slice. An index is never normalized
    // or interpreted as a template supplied by a checkpoint.
    private static string? Index(string name, string prefix)
    {
        if (!name.StartsWith(prefix, StringComparison.Ordinal)) return null;
        int end = name.IndexOf('.', prefix.Length);
        if (end <= prefix.Length || name.AsSpan(prefix.Length, end - prefix.Length)
            .ContainsAnyExceptInRange('0', '9')) return null;
        return name[prefix.Length..(end + 1)];
    }
}
