using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using global::Onnx;

namespace InfiniteGPU.Formats.Onnx.Graph;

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
        if (requested == 0 && TryAttention(inputs, microBatches) is { } attention) return attention;
        var divisions = RequiredDivisions(forceBranches: false);
        return divisions is { Count: > 0 } ? Expand(divisions, inputs, microBatches, forceBranches: false) : null;
    }

    // Measure indivisible windows before rewriting the graph. Every oversized product
    // must fit after the same rewrite, including when a user requests an explicit width.
    private Dictionary<int, Division>? RequiredDivisions(bool forceBranches)
    {
        var divisions = new Dictionary<int, Division>();
        var window = new StageWindow(graph, budget.Limits);
        int first = 0, tiles = 0;
        int extra = forceBranches ? 0 : requested - (graph.CanCut.Count(c => c) - 1);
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
            foreach (var projection in Preferred(node))
            {
                var division = Allocate(projection, forceBranches ? requested : Math.Max(2, extra + 1));
                if (division == null || forceBranches && division.Widths.Length != requested) continue;
                tiles += division.Widths.Length;
                // Every oversized operation consumes a share of the finite stage
                // budget. Bound graph growth even with adversarial repeated uses.
                if (tiles > 2 * StagePlanner.MaxStages) return null;
                divisions.Add(op.SourceIndex, forceBranches ? division with { Parallel = true } : division);
                extra -= division.Widths.Length;
                break;
            }
        }
        return divisions;
    }

    private PartitionGraph? Expand(Dictionary<int, Division> divisions,
        IReadOnlyDictionary<string, TensorLayout> inputs, int microBatches, bool forceBranches)
    {
        if (forceBranches && divisions.Count > 1)
        {
            var links = Connect(divisions);
            if (links.Outgoing.Count > 0)
            {
                try
                {
                    var plan = Expand(links.Divisions, inputs, microBatches, true, links);
                    if (plan != null && plan.Nodes.Sum(n => n.SerializedBytes) <= budget.MaximumTransferBytes)
                        return plan;
                }
                catch (NotSupportedException)
                {
                    // A slice may violate a dynamic-axis proof. Keep the ordinary
                    // assembly if it still meets the explicit placement contract.
                }
            }
        }
        return Expand(divisions, inputs, microBatches, forceBranches, null);
    }

    private PartitionGraph? Expand(Dictionary<int, Division> divisions,
        IReadOnlyDictionary<string, TensorLayout> inputs, int microBatches, bool forceBranches, Connections? links)
    {
        _localOperations.Clear();

        var weights = OnnxWeights.ForRewrite(graph);
        var parallel = new List<string[]>();
        var model = Rewrite(divisions, weights, parallel, links);
        return Schedule(model, weights, inputs, microBatches, forceBranches, parallel);
    }

    private PartitionGraph? Schedule(ModelProto model, OnnxWeights weights,
        IReadOnlyDictionary<string, TensorLayout> inputs, int microBatches, bool forceBranches,
        List<string[]> parallel)
    {
        var expanded = new OnnxGraph(model, inputs, weights, token, originalModel: graph.OriginalModel,
            schemas: graph.Schemas, shapes: graph.Shapes, target: graph.Target);
        expanded = PortableAttention(expanded, inputs, budget, microBatches, token);
        // Keep generated slices, casts and masks with their admitted product.
        // Moving an intermediate to another provider would add an IGT round trip.
        foreach (var name in _localOperations) expanded.CanCut[expanded[name].Producer + 1] = false;
        if (microBatches > 1) MicroBatches.Inspect(expanded, inputs, canReplicate: true, budget.Gradients, token);
        var planner = new StagePlanner(expanded, budget, forceBranches ? 0 : requested, token);
        var result = planner.TryPlan(0);
        if (result == null || parallel.Count == 0) return result;
        var plan = planner.ExposeBranches(result, parallel);
        if (forceBranches && parallel.Any(products => !Independent(plan, expanded, products))) return null;
        return plan;
    }

    private ModelProto Rewrite(Dictionary<int, Division> divisions, OnnxWeights weights, List<string[]> parallel, Connections? links)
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
            var incoming = links?.Incoming.GetValueOrDefault(i);
            var outgoing = links?.Outgoing.GetValueOrDefault(i);
            var domain = division.Projection.AssemblyDomain;
            int offset = 0;
            foreach (int width in division.Widths)
            {
                int begin = target.Node.Count;
                string? local = incoming == null ? null : ReceiveParts(target, incoming, domain, results.Count);
                string product = Emit(division.Projection, offset, width, target, weights, local);
                results.Add(outgoing == null ? product : SendParts(target, outgoing, domain, results.Count, product));
                for (int n = begin; n + 1 < target.Node.Count; n++) _localOperations.Add(target.Node[n].Output[0]);
                offset += width;
            }
            if (division.Parallel) parallel.Add(results.ToArray());
            if (outgoing == null) Assemble(division.Projection, results, target);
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
