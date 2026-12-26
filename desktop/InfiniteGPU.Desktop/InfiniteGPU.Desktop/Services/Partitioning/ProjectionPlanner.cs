using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Onnx;

namespace InfiniteGPU.Desktop.Services.Partitioning;

/// <summary>Lower oversized operators into ordinary, independently executable ONNX graphs.</summary>
internal sealed partial class ProjectionPlanner(OnnxGraph graph, StageBudget budget, int requested, CancellationToken token)
{
    private readonly HashSet<string> _annotations = graph.Model.Graph.ValueInfo
        .Select(v => v.Name).ToHashSet(StringComparer.Ordinal);
    private readonly List<string> _localOperations = [];
    private sealed record Division(Projection Projection, int[] Widths, bool Parallel);

    internal PartitionGraph? TryPlan(IReadOnlyDictionary<string, TensorLayout> inputs, int microBatches)
    {
        if (budget.WireCeiling == 0 || requested == 1 || budget.MaximumStages < 2 || requested > budget.MaximumStages)
            return null;
        var divisions = new Dictionary<int, Division>();
        var window = new StageWindow(graph);
        int first = 0, tiles = 0;
        int extra = requested - (graph.CanCut.Count(c => c) - 1);
        for (int i = 0; i < graph.Nodes.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            if (!graph.CanCut[i + 1]) continue;
            var op = graph.Nodes[i];
            window.Measure(first, i + 1);
            first = i + 1;
            bool oversized = budget.Eligible(window) == 0;
            if (!oversized && extra <= 0) continue;

            var node = graph.Model.Graph.Node[op.SourceIndex];
            var candidates = Candidates(node);
            // A cut on the leading storage axis uses one contiguous HTTP range.
            // Prefer it to a column read per row for immutable Hub checkpoints.
            if (graph.Weights.Pinned)
                candidates = candidates.OrderBy(p => p.Parts.Any(v => v.Tensor != null && v.Axis != 0));
            foreach (var projection in candidates)
            {
                var division = Allocate(projection, Math.Max(2, extra + 1));
                if (division == null) continue;
                tiles += division.Widths.Length;
                // Every oversized operation consumes a share of the finite stage
                // budget. Bound graph growth even with adversarial repeated uses.
                if (tiles > 2 * StagePlanner.MaxStages) return null;
                divisions.Add(op.SourceIndex, division);
                extra -= division.Widths.Length;
                break;
            }
        }
        if (divisions.Count == 0) return null;

        var weights = OnnxWeights.ForRewrite(graph);
        var parallel = new List<string[]>();
        var model = Rewrite(divisions, weights, parallel);
        var expanded = new OnnxGraph(model, inputs, weights, token, originalModel: graph.Model);
        // Keep generated slices, casts and masks with their admitted product.
        // Moving an intermediate to another provider would add an IGT round trip.
        foreach (var name in _localOperations) expanded.CanCut[expanded[name].Producer + 1] = false;
        if (microBatches > 1) MicroBatches.Validate(expanded, inputs.First().Value.Dimensions[0]);
        var planner = new StagePlanner(expanded, budget, requested, token);
        var result = planner.TryPlan(0);
        return result == null || parallel.Count == 0 ? result : planner.ExposeBranches(result, parallel);
    }

    private ModelProto Rewrite(Dictionary<int, Division> divisions, OnnxWeights weights, List<string[]> parallel)
    {
        var source = graph.Model.Graph;
        var model = graph.CreateHeader();
        var target = model.Graph = graph.CreateGraph(0);
        target.Input.Add(source.Input);
        target.Output.Add(source.Output);
        target.ValueInfo.Add(source.ValueInfo);
        target.Initializer.Add(source.Initializer);
        target.SparseInitializer.Add(source.SparseInitializer);

        // A projected transpose or constant is prepared from the slice on each
        // worker. Preserve the original preparation only for other live consumers.
        var needed = new bool[graph.ValueCount];
        foreach (var output in graph.Results) needed[output.Id] = true;
        var retained = new bool[graph.Nodes.Length];
        for (int i = graph.Nodes.Length - 1; i >= 0; i--)
        {
            var op = graph.Nodes[i];
            if (op.IsWeightPreparation && !op.Outputs.Any(t => needed[t.Id])) continue;
            retained[op.SourceIndex] = true;
            var inputs = divisions.TryGetValue(op.SourceIndex, out var cut) ? Unchanged(cut.Projection) : op.Inputs;
            foreach (var input in inputs) needed[input.Id] = true;
        }
        for (int i = 0; i < source.Node.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            if (!retained[i]) continue;
            if (!divisions.TryGetValue(i, out var division))
            {
                target.Node.Add(source.Node[i]);
                continue;
            }
            var results = new List<string>(division.Widths.Length);
            int offset = 0;
            foreach (int width in division.Widths)
            {
                int begin = target.Node.Count;
                results.Add(Emit(division.Projection, offset, width, target, weights));
                for (int n = begin; n + 1 < target.Node.Count; n++) _localOperations.Add(target.Node[n].Output[0]);
                offset += width;
            }
            if (division.Parallel) parallel.Add(results.ToArray());
            Assemble(division.Projection, results, target);
        }
        return model;
    }

    private Division? Allocate(Projection projection, int minimum)
    {
        int width = projection.Width;
        int limit = Math.Min(width, requested == 0 ? budget.MaximumStages : requested);
        int count = Math.Min(minimum, limit);
        var capacities = new Dictionary<int, int>();
        int Workers(int size)
        {
            if (!capacities.TryGetValue(size, out int workers))
                capacities.Add(size, workers = Eligible(projection, size));
            return workers;
        }
        int Largest(int upper, int required)
        {
            int low = 0;
            while (low < upper)
            {
                int mid = low + (upper - low + 1) / 2;
                if (Workers(mid) >= required) low = mid;
                else upper = mid - 1;
            }
            return low;
        }

        // Probe the common balanced case first. Otherwise find the largest
        // affordable width in logarithmic time, without enumerating channels.
        int average = 1 + (width - 1) / count;
        bool parallel = requested == 0 && budget.Count >= 2;
        int workers = Workers(average);
        if (workers == 0)
        {
            if (Workers(1 + (width - 1) / limit) == 0) return null;
            int max = Largest(average - 1, 1);
            count = 1 + (width - 1) / max;
            average = 1 + (width - 1) / count;
            workers = Workers(average);
        }
        var sizes = new List<int>(count);
        if (parallel && workers < count)
        {
            // Eligibility sets are nested with increasing width. If a smaller
            // PC can cover the remainder, make a distinct band for that PC.
            int upper = width - 1;
            long total = 0;
            for (int rank = 1; rank <= Math.Min(limit, budget.Count) && total < width; rank++)
            {
                upper = Largest(upper, rank);
                if (upper == 0) break;
                sizes.Add(upper);
                total += upper;
            }
            if (total < width)
            {
                parallel = sizes.Count > 1 && sizes[1] >= average;
                sizes.Clear();
            }
            else count = sizes.Count;
        }
        var widths = new int[count];
        int left = width;
        for (int i = count - 1; i >= 0; i--)
        {
            int fair = 1 + (left - 1) / (i + 1);
            widths[i] = sizes.Count == 0 ? fair : Math.Min(fair, sizes[i]);
            left -= widths[i];
        }
        return new(projection, widths, parallel);
    }
}
