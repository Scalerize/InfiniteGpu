namespace InfiniteGPU.Compute.Operators;

/// <summary>Validate the portion of a program visible to a scheduler that never sees private tensor data.</summary>
public static class ProgramLinks
{
    /// <summary>Verify the width of the partial order, even when independent branches start
    /// at different levels. A direct edge that bypasses another stage is not a second branch.</summary>
    public static void RequireIndependent<T>(IReadOnlyList<T> stages, int width, Func<T, IReadOnlyList<int>> parents)
    {
        int n = stages.Count;
        if (width is < 2 or > 4 || n <= width || n > 256)
            throw new ArgumentException("The graph needs independent branches and a reduction.");
        var ancestors = new System.Collections.BitArray[n];
        for (int i = 0; i < n; i++)
        {
            var before = ancestors[i] = new(n);
            foreach (int parent in parents(stages[i]))
            {
                if ((uint)parent >= i) throw new ArgumentException("A dependency is out of order.");
                before.Or(ancestors[parent]);
                before[parent] = true;
            }
        }
        // Dilworth's theorem. The minimum chain cover equals n minus the maximum
        // matching in the bipartite graph of the transitive closure.
        var next = new int[n];
        Array.Fill(next, -1);
        var seen = new int[n];
        int chains = n;
        for (int i = 1; i < n; i++)
            if (Extend(i, i) && --chains < width)
                throw new ArgumentException("The graph does not contain the requested independent tensor branches.");

        bool Extend(int stage, int pass)
        {
            for (int parent = stage - 1; parent >= 0; parent--)
            {
                if (!ancestors[stage][parent] || seen[parent] == pass) continue;
                seen[parent] = pass;
                if (next[parent] != -1 && !Extend(next[parent], pass)) continue;
                next[parent] = stage;
                return true;
            }
            return false;
        }
    }

    public static void Check<T>(IReadOnlyList<T> stages, int stageIndex, IReadOnlySet<string> original,
        IReadOnlyList<string> inputs, IReadOnlyList<int> parents, Func<T, IReadOnlyList<string>> outputs)
    {
        if ((uint)stageIndex >= stages.Count) throw new ArgumentException("Invalid stage ordinal.");
        var declared = new HashSet<string>(inputs, StringComparer.Ordinal);
        if (declared.Count != inputs.Count) throw new ArgumentException("Duplicate stage input tensor.");
        var required = new HashSet<string>(declared, StringComparer.Ordinal);
        foreach (int parent in parents)
        {
            if ((uint)parent >= stageIndex) throw new ArgumentException("A dependency is out of order.");
            bool consumed = false;
            foreach (var name in outputs(stages[parent]))
            {
                if (!declared.Contains(name)) continue;
                if (!required.Remove(name)) throw new ArgumentException("Two predecessors supply the same tensor.");
                consumed = true;
            }
            if (!consumed) throw new ArgumentException("A dependency supplies no input tensor.");
        }
        if (!required.IsSubsetOf(original)) throw new ArgumentException("An input tensor has no source.");
    }
}
