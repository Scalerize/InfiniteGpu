using System;
using System.Collections.Generic;
using System.Linq;

namespace InfiniteGPU.Desktop.Services.Partitioning;

internal sealed partial class ProjectionPlanner
{
    /// <summary>Here the requested count denotes parallel bands, excluding the prefix and
    /// rendezvous. Never claim tensor parallelism for a merely sequential partition.</summary>
    internal PartitionGraph PlanTensorBranches(IReadOnlyDictionary<string, TensorLayout> inputs, int microBatches)
    {
        if (requested is < 2 or > 4 || budget.MaximumStages <= requested)
            throw new NotSupportedException("A tensor plan requires two to four bands and space for their reduction.");

        if (TryAttention(inputs, microBatches) is { } attention) return attention;
        var required = RequiredDivisions(forceBranches: true)
            ?? throw new NotSupportedException("The selected tensor width exceeds the stage limit.");
        if (required.Count != 0)
            return Expand(required, inputs, microBatches, forceBranches: true)
                ?? throw new NotSupportedException("The selected tensor width cannot fit all oversized projections.");

        // Favor a static weight split over a split that only redistributes activations.
        // Bound the number of complete graph rewrites even on graphs with thousands of projections.
        var candidates = graph.Nodes.SelectMany(operation =>
        {
            token.ThrowIfCancellationRequested();
            var node = graph.Model.Graph.Node[operation.SourceIndex];
            return Candidates(node).Where(p => p.Width >= requested)
                .Select(p => (operation.SourceIndex, Cut: p,
                    Weight: p.Parts.Where(part => part.Tensor != null)
                        .Select(part => graph[node.Input[part.Slot]].Layout.ByteCount).DefaultIfEmpty(0).Max(),
                    Output: graph[node.Output[0]].Layout.ByteCount));
        }).OrderByDescending(item => item.Weight).ThenBy(item => StridedRead(item.Cut))
          .ThenByDescending(item => item.Cut.OutputAxis >= 0).ThenByDescending(item => item.Output).Take(8);

        foreach (var candidate in candidates)
        {
            var division = Allocate(candidate.Cut, requested);
            if (division == null || division.Widths.Length != requested) continue;
            var cuts = new Dictionary<int, Division> { [candidate.SourceIndex] = division with { Parallel = true } };
            try
            {
                var plan = Expand(cuts, inputs, microBatches, forceBranches: true);
                if (plan != null && plan.Nodes.Sum(n => n.SerializedBytes) <= budget.MaximumTransferBytes)
                    return plan;
            }
            catch (NotSupportedException)
            {
                // A legal product may have several lowerings. An inadmissible
                // axis on one candidate does not disqualify another axis.
            }
        }
        throw new NotSupportedException("No admitted projection can form the requested independent tensor branches.");
    }

    private static bool Independent(PartitionGraph plan, OnnxGraph expanded, string[] products)
    {
        var ranks = new HashSet<int>();
        foreach (string product in products)
        {
            int operation = expanded[product].Producer;
            var owner = plan.Nodes.First(stage => operation < stage.EndNodeIndex);
            if (!ranks.Add(owner.Id) || owner.NextNodes.Count == 0) return false;
        }
        // Every rank may depend on the prefix. None can depend on another rank.
        var fromRank = new bool[plan.Nodes.Count];
        foreach (var stage in plan.Nodes)
        {
            bool follows = stage.PreviousNodes.Any(parent => fromRank[parent.Id]);
            if (follows && ranks.Contains(stage.Id)) return false;
            fromRank[stage.Id] = follows || ranks.Contains(stage.Id);
        }
        return plan.Nodes.Count(stage => stage.NextNodes.Count == 0) == 1;
    }
}
