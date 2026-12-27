using System;
using System.Collections.Generic;
using System.Linq;

namespace InfiniteGPU.Desktop.Services.Partitioning;

internal sealed partial class ProjectionPlanner
{
    private PartitionGraph? TryAttention(IReadOnlyDictionary<string, TensorLayout> inputs, int batches) =>
        HeadPlans(inputs, batches, optional: false).FirstOrDefault();

    private IEnumerable<PartitionGraph> HeadPlans(IReadOnlyDictionary<string, TensorLayout> inputs,
        int batches, bool optional)
    {
        int maximum = Math.Min(4, budget.MaximumStages - 1);
        int minimum = Math.Max(2, requested);
        if (maximum < minimum || graph.HasVariableSize || !graph.Nodes.Any(n => n.Operator.Name is "Softmax" or "Attention" or "MultiHeadAttention"))
            yield break;
        var regions = new AttentionRegions(graph, token);
        int attempts = 0;
        foreach (var group in HeadGroups(regions, minimum, optional))
        foreach (int width in HeadWidths(Math.Min(maximum, group.Max(r => r.Heads)), optional))
        {
            token.ThrowIfCancellationRequested();
            if (++attempts > 4) yield break;
            if (group.Sum(item => Math.Min(width, item.Heads)) >= budget.MaximumStages) continue;
            PartitionGraph? plan;
            try
            {
                _localOperations.Clear();
                var weights = OnnxWeights.ForRewrite(graph);
                var edits = group.Select(region =>
                    Distribute(regions, region, Math.Min(width, region.Heads), weights)).ToArray();
                var products = edits.Select(item => item.Products).ToList();
                plan = Schedule(Substitute(edits), weights, inputs, batches, true, products);
            }
            catch (NotSupportedException)
            {
                // A proven single-product partition can still work when a complete
                // attention branch fails its microbatch or transfer proof.
                continue;
            }
            if (plan != null && plan.Nodes.Sum(n => n.SerializedBytes) <= budget.MaximumTransferBytes)
                yield return plan;
        }
    }

    private IEnumerable<AttentionRegion[]> HeadGroups(AttentionRegions regions, int minimum, bool optional)
    {
        var candidates = regions.Find(minimum, token);
        if (optional)
        {
            var dominant = candidates.MaxBy(item => item.Work);
            if (dominant != null && dominant.Work > graph.TotalWork - dominant.Work) yield return [dominant];
            yield break;
        }

        // Every indivisible oversized score must be lowered in the same graph.
        // Rewriting one layer at a time would fail admission on the next layer.
        var window = new StageWindow(graph);
        var required = candidates.Where(r => Oversized(r.Score) || r.Path.Any(Oversized) || Oversized(r.Product))
            .Take(budget.MaximumStages / minimum + 1).ToArray();
        if (required.Length > 0)
        {
            if (required.Length * minimum >= budget.MaximumStages) yield break;
            var outputs = required.Select(r => r.Product).ToHashSet();
            if (required.Any(r => r.Product != r.Score && outputs.Contains(r.Score))) yield break;
            yield return required;
            yield break;
        }

        foreach (var candidate in candidates.OrderByDescending(item => item.Work).Take(4)) yield return [candidate];

        bool Oversized(int index)
        {
            window.Measure(index, index + 1);
            return budget.Eligible(window.MinimumRequired, window.WireBytes, window.RemoteRuns) == 0;
        }
    }

    // Favor simultaneous ranks, then smaller fan-outs. When a full plan is
    // impossible, even a lone computer can execute several bands in sequence.
    private IEnumerable<int> HeadWidths(int maximum, bool optional)
    {
        if (requested > 0)
        {
            yield return requested;
            yield break;
        }
        int preferred = Math.Min(maximum, budget.Count);
        for (int width = preferred; width >= 2; width--) yield return width;
        if (!optional)
            for (int width = Math.Max(2, preferred + 1); width <= maximum; width++) yield return width;
    }
}
