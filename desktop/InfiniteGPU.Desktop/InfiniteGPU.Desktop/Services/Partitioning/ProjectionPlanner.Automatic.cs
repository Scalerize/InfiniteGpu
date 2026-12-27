using System;
using System.Collections.Generic;
using System.Linq;

namespace InfiniteGPU.Desktop.Services.Partitioning;

internal sealed partial class ProjectionPlanner
{
    /// <summary>Retain the admitted layer plan unless an independent projection is cheaper.
    /// Limit speculative rewrites to a dominant product or attention region. Splitting every small operation
    /// would add a rendezvous at every layer and duplicate an arbitrary amount of metadata.</summary>
    internal PartitionGraph Optimize(PartitionGraph layers, IReadOnlyDictionary<string, TensorLayout> inputs,
        int microBatches)
    {
        int ranks = Math.Min(4, Math.Min(budget.Count, budget.MaximumStages - 1));
        if (ranks < 2 || graph.Nodes.Length == 0) return layers;
        var best = layers;
        long baselineBytes = 0;
        double? score = null;
        if (budget.CompareWholeAndBranches)
            foreach (var plan in HeadPlans(inputs, microBatches, optional: true)) Compare(plan);

        var dominant = graph.Nodes.MaxBy(op => op.Work)!;
        if (dominant.Work <= graph.TotalWork - dominant.Work) return best;

        var node = graph.Model.Graph.Node[dominant.SourceIndex];
        foreach (var projection in Preferred(node))
        {
            token.ThrowIfCancellationRequested();
            var split = Allocate(projection, Math.Min(ranks, projection.Width));
            if (split is not { Parallel: true } || split.Widths.Length > ranks) continue;
            PartitionGraph? candidate;
            try
            {
                candidate = Expand(new() { [dominant.SourceIndex] = split }, inputs, microBatches, forceBranches: true);
            }
            catch (NotSupportedException)
            {
                // Optional lowering can fail an axis-independence or operator check.
                // Keep the original, already validated schedule in that case.
                continue;
            }
            if (candidate == null) continue;
            if (Compare(candidate)) break;
        }
        return best;

        bool Compare(PartitionGraph candidate)
        {
            var cost = PlacementCost.Measure(candidate, budget, token);
            if (cost.Concurrent < 2) return false;
            if (score == null)
            {
                var baseline = PlacementCost.Measure(layers, budget, token);
                baselineBytes = baseline.StageBytes;
                score = baseline.Score(graph, budget, baselineBytes);
            }
            double proposed = cost.Score(graph, budget, baselineBytes);
            if (proposed < score)
            {
                best = candidate;
                score = proposed;
            }
            return true;
        }
    }
}
