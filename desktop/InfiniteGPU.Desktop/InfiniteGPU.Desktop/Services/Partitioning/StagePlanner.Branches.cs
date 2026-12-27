using System;
using System.Collections.Generic;
using System.Linq;

namespace InfiniteGPU.Desktop.Services.Partitioning;

internal sealed partial class StagePlanner
{
    // The usual minimum-stage solution may merge the last product with Concat,
    // forcing it to wait for every other worker. Keep the same admitted solution
    // as a fallback whenever extra boundaries would exceed memory or stage limits.
    internal PartitionGraph ExposeBranches(PartitionGraph plan, List<string[]> groups)
    {
        var cuts = new SortedSet<int>(plan.Nodes.Select(p => p.EndNodeIndex)) { 0 };
        foreach (var group in groups)
        {
            token.ThrowIfCancellationRequested();
            int first = graph[group[0]].Producer;
            while (first > 0 && !graph.CanCut[first]) first--;
            // A band can start by slicing a graph feed, then consume an activation
            // prepared before all bands (e.g. a transposed batch of vectors). Inspect
            // the entire group so the shared producer cannot end up on the first rank.
            int last = group.Max(name => graph[name].Producer);
            for (int i = first; first > 0 && i <= last; i++)
            {
                if (!graph.Nodes[i].Inputs.Any(edge => edge.Producer >= 0 && edge.Producer < first)) continue;
                cuts.Add(first);
                break;
            }
            foreach (var name in group)
            {
                int end = graph[name].Producer + 1;
                if (graph.CanCut[end]) cuts.Add(end);
            }
        }
        if (cuts.Count > budget.MaximumStages + 1 || cuts.Count == plan.Nodes.Count + 1) return plan;
        int start = 0;
        foreach (int end in cuts)
        {
            if (end == 0) continue;
            _window.Measure(start, end);
            if (!_window.HasOutput || budget.Eligible(_window) == 0) return plan;
            start = end;
        }
        return Build(cuts.ToArray(), plan.TotalModelMemoryBytes);
    }
}
