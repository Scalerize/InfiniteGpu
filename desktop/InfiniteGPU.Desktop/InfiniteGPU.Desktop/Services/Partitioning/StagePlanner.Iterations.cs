using System;
using System.Collections.Generic;
using System.Linq;

namespace InfiniteGPU.Desktop.Services.Partitioning;

internal sealed partial class StagePlanner
{
    internal PartitionGraph? TryIterationGroups(IReadOnlyDictionary<string, TensorLayout> inputs, int batches)
    {
        if (!budget.AllowIterationReuse || budget.Gradients != null || requested < 3 ||
            requested > budget.MaximumStages || requested * (long)batches > budget.MaxStageRuns) return null;
        var program = IterationGroups.Lower(graph, inputs, requested - 1, token);
        if (program == null) return null;
        var rewritten = new StagePlanner(program.Graph, budget, 2, token);
        var plan = rewritten.SeedAndBody(program.Cut);
        if (plan == null) return null;
        var seed = plan.Nodes[0];
        var first = plan.Nodes[1];
        var states = program.StateInputs.ToHashSet(StringComparer.Ordinal);
        if (states.Count != first.OutputNames.Count || !states.IsSubsetOf(seed.OutputNames) ||
            !states.IsSubsetOf(first.InputNames) ||
            seed.SerializedBytes + first.SerializedBytes * (requested - 1L) > budget.MaximumTransferBytes / batches)
            return null;

        var invariant = first.InputNames.Where(n => !states.Contains(n)).ToArray();
        first.InputNames = [.. program.StateInputs, .. invariant];
        bool alsoSeed = invariant.Intersect(seed.OutputNames, StringComparer.Ordinal).Any();
        plan.LeafNodes.Clear();
        for (int id = 2; id < requested; ++id)
        {
            token.ThrowIfCancellationRequested();
            var previous = plan.Nodes[^1];
            var repeated = new PartitionNode
            {
                Id = id, ProgramIndex = first.Id, Analysis = first.Analysis,
                StartNodeIndex = first.StartNodeIndex, EndNodeIndex = first.EndNodeIndex,
                EstimatedMemoryBytes = first.EstimatedMemoryBytes, SerializedBytes = first.SerializedBytes,
                TransferBytes = first.TransferBytes, ExecutionLevel = id, NodeIndices = first.NodeIndices,
                InputNames = [.. first.OutputNames, .. invariant], OutputNames = first.OutputNames,
                PreviousNodes = alsoSeed ? [seed, previous] : [previous]
            };
            foreach (var parent in repeated.PreviousNodes) parent.NextNodes.Add(repeated);
            plan.Nodes.Add(repeated);
            plan.ExecutionLevels.Add(id, [repeated]);
        }
        plan.LeafNodes.Add(plan.Nodes[^1]);
        return plan;
    }

    private PartitionGraph? SeedAndBody(int cut)
    {
        int n = graph.Nodes.Length;
        _window.Measure(0, cut);
        if (!_window.HasOutput || budget.Eligible(_window) == 0) return null;
        _window.Measure(cut, n);
        if (!_window.FitsTransfer(repeat: true) || budget.Eligible(_window) == 0) return null;
        _window.Measure(0, n);
        return Build([0, cut, n], _window.Required);
    }
}
