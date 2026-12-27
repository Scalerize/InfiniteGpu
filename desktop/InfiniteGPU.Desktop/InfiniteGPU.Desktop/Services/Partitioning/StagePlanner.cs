using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace InfiniteGPU.Desktop.Services.Partitioning;

/// <summary>
/// Contiguous topological intervals ensure an acyclic quotient graph even with residual connections.
/// The dynamic program scores actual imported tensors once per destination, not once per graph edge.
/// </summary>
internal sealed partial class StagePlanner(OnnxGraph graph, StageBudget budget, int requested, CancellationToken token)
{
    internal const int MaxStages = 256;
    private const int MaxCuts = 1024;
    private readonly StageWindow _window = new(graph, budget.Limits);
    private readonly record struct Path(int Count, int Previous, double Cost);

    public PartitionGraph Plan(long sourceBytes) => TryPlan(sourceBytes) ?? throw NoPlan();

    internal PartitionGraph? TryPlan(long sourceBytes)
    {
        if (requested is < 0 or > MaxStages) throw new ArgumentOutOfRangeException(nameof(requested));
        if (requested > budget.MaximumStages) return null;
        int n = graph.Nodes.Length;
        _window.Measure(0, n);
        long graphBytes = _window.WireBytes;
        long compact = _window.RequiredFor(graphBytes);
        bool compactFits = _window.FitsTransfer();
        // A normalized graph or a rewritten projection is a different executable. Charge
        // and emit its validated bytes even when no partition boundary is needed.
        bool original = sourceBytes > 0 && sourceBytes <= Array.MaxLength && !graph.Weights.HasExternal &&
            ReferenceEquals(graph.OriginalModel, graph.Model);
        if (original) _window.IncludeOriginalFeeds();
        long wholeSize = original ? sourceBytes : _window.WireBytes;
        long whole = _window.RequiredFor(wholeSize);
        if (requested <= 1 && _window.FitsTransfer() &&
            budget.Eligible(whole, wholeSize, _window.RemoteRuns, terminal: true) > 0)
            return Build([0, n], whole, original ? wholeSize : null);
        if (requested <= 1 && original && compactFits && n > 0 &&
            budget.Eligible(compact, graphBytes, terminal: true) > 0)
            return Build([0, n], whole);
        if (n == 0 || requested == 1 || n < requested || budget.MaximumStages < 2) return null;

        int limit = requested == 0 ? budget.MaximumStages : requested;
        if (graphBytes > limit * budget.WireCeiling) return null;
        bool pairs = requested <= 2 && n > 1 && graphBytes <= 2 * budget.WireCeiling;
        var tail = pairs || n >= MaxCuts ? TerminalCosts() : [];
        if (pairs && BestPair(tail) is > 0 and var cut) return Build([0, cut, n], whole);
        if (requested == 2) return null;

        int[] allowed = Enumerable.Range(0, n + 1).Where(i => graph.CanCut[i]).ToArray();
        if (allowed.Length <= requested) return null;
        int[] cuts = allowed.Length > MaxCuts ? Candidates(allowed, tail) : allowed;
        if (cuts.Length == 0) return null;
        int width = requested == 0 ? 1 : requested + 1;
        var paths = new Path[checked(cuts.Length * width)];
        for (int i = 0; i < cuts.Length - 1; i++)
        {
            token.ThrowIfCancellationRequested();
            int origin = i * width;
            int firstDepth = requested == 0 || i == 0 ? 0 : Math.Max(1, requested - (cuts.Length - 1 - i));
            int lastDepth = requested == 0 ? 0 : Math.Min(i, requested - 1);
            if (i != 0)
            {
                while (firstDepth <= lastDepth && paths[origin + firstDepth].Count == 0) firstDepth++;
                if (firstDepth > lastDepth) continue;
            }

            _window.Start(cuts[i]);
            int cursor = cuts[i];
            for (int j = i + 1; j < cuts.Length; j++)
            {
                if (!Advance(ref cursor, cuts[j])) break;
                if (!_window.HasOutput) continue;
                int eligible = budget.Eligible(_window);
                if (eligible == 0) continue;

                double cost = Cost(eligible);
                int minimum = requested == 0 ? 0 : Math.Max(firstDepth, requested - (cuts.Length - j));
                for (int depth = minimum; depth <= lastDepth; depth++)
                {
                    var previous = paths[origin + depth];
                    if (i != 0 && previous.Count == 0 || previous.Count >= limit) continue;
                    int count = previous.Count + 1;
                    ref var best = ref paths[j * width + (requested == 0 ? 0 : count)];
                    double score = previous.Cost + cost;
                    if (best.Count == 0 || count < best.Count || (count == best.Count && score < best.Cost))
                        best = new Path(count, i, score);
                }
            }
        }

        int last = cuts.Length - 1;
        int stages = paths[last * width + requested].Count;
        if (cuts != allowed && (stages == 0 || requested == 0 && stages > 3))
        {
            int target = stages == 0 ? limit : stages - 1;
            if (graphBytes <= target * budget.WireCeiling && Recover(allowed, tail, target) is { } path)
                return Build(path, whole);
        }
        if (stages == 0) return null;
        var boundaries = new int[stages + 1];
        for (int depth = stages; depth > 0; depth--)
        {
            boundaries[depth] = cuts[last];
            last = paths[last * width + (requested == 0 ? 0 : depth)].Previous;
        }
        return Build(boundaries, whole);
    }

    private bool Advance(ref int cursor, int end)
    {
        while (cursor < end)
        {
            if ((cursor & 255) == 0) token.ThrowIfCancellationRequested();
            _window.Append(cursor++);
            // The final copy may shrink as later operators consume large intermediates.
            // External feeds cannot shrink while growing a window to the right.
            if (!_window.FitsInputs || _window.WireBytes > budget.WireCeiling || _window.MinimumRequired > budget.Ceiling)
                return false;
        }
        if (end == graph.Nodes.Length) _window.Finish();
        return _window.WireBytes <= budget.WireCeiling && _window.MinimumRequired <= budget.Ceiling;
    }

    private int[] Candidates(int[] allowed, double[] tail)
    {
        int n = graph.Nodes.Length;
        // Bound path memory and the number of rescans on very large graphs. Retain capacity
        // anchors, roughly uniform opportunities, and the cheapest seam in each bucket.
        var anchors = new SortedSet<int> { 0, n };
        int earliest = Array.FindIndex(tail, double.IsFinite);
        if (earliest < 0) return [];
        anchors.Add(earliest);
        anchors.Add(Array.FindLastIndex(tail, double.IsFinite));
        int cursor = 0;
        for (int i = 0; i < MaxStages && cursor < n; i++)
        {
            _window.Start(cursor);
            int best = cursor;
            int start = Array.BinarySearch(allowed, cursor);
            for (int j = start + 1; j < allowed.Length; j++)
            {
                if (!Advance(ref cursor, allowed[j])) break;
                if (_window.HasOutput && budget.Eligible(_window) > 0) best = cursor;
            }
            if (!anchors.Add(best)) break;
            cursor = best;
        }

        var crossing = new long[n + 2];
        foreach (var edge in graph.Values)
        {
            if (edge.Producer < 0) continue;
            checked
            {
                crossing[edge.Producer + 1] += edge.Bytes;
                crossing[edge.LastUse + 1] -= edge.Bytes;
            }
        }
        for (int i = 1; i <= n; i++) crossing[i] = checked(crossing[i] + crossing[i - 1]);
        int bins = Math.Max(Math.Max(requested, 32), Math.Min((MaxCuts - MaxStages) / 2, 4_000_000 / n));
        for (int b = 0; b < bins; b++)
        {
            int from = 1 + (int)((long)b * (allowed.Length - 2) / bins);
            int until = 1 + (int)((long)(b + 1) * (allowed.Length - 2) / bins);
            int best = allowed[from];
            for (int j = from + 1; j < until; j++)
                if (crossing[allowed[j]] < crossing[best]) best = allowed[j];
            anchors.Add(best);
            anchors.Add(allowed[(from + until) / 2]);
        }
        return anchors.ToArray();
    }

    private PartitionGraph Build(int[] boundaries, long whole, long? sourceBytes = null)
    {
        bool original = sourceBytes.HasValue;
        var result = new PartitionGraph
        {
            TotalModelMemoryBytes = whole,
            IsPartitioned = boundaries.Length > 2,
            ReuseSource = original
        };
        var owners = new int[graph.Nodes.Length];
        for (int i = 0; i + 1 < boundaries.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            int start = boundaries[i], end = boundaries[i + 1];
            bool last = end == graph.Nodes.Length;
            _window.Measure(start, end);
            var part = new PartitionNode
            {
                Id = i, StartNodeIndex = start, EndNodeIndex = end,
                EstimatedMemoryBytes = original ? whole : _window.Required,
                // A pinned graph may become self-contained after loading its
                // small shape inputs. Reuse preserves its exact protobuf header.
                TransferBytes = _window.TransferBytes, SerializedBytes = sourceBytes ?? _window.WireBytes,
                NodeIndices = new List<int>(end - start),
                Analysis = graph
            };
            var feeds = new HashSet<int>();
            var predecessors = new SortedSet<int>();
            for (int j = start; j < end; j++)
            {
                var node = graph.Nodes[j];
                owners[j] = i;
                part.NodeIndices.Add(node.SourceIndex);
                foreach (var input in node.Inputs) AddInput(input);
                if (!last)
                    foreach (var output in node.Outputs)
                        if (output.LastUse >= end) part.OutputNames.Add(output.Name);
            }
            if (last)
                foreach (var output in graph.Results)
                {
                    AddInput(output);
                    part.OutputNames.Add(output.Name);
                }
            if (original)
                foreach (var input in graph.Model.Graph.Input)
                    if (graph[input.Name].Producer == TensorEdge.GraphInput && !feeds.Contains(graph[input.Name].Id))
                        part.InputNames.Add(input.Name);
            foreach (int previous in predecessors)
            {
                var parent = result.Nodes[previous];
                part.PreviousNodes.Add(parent);
                parent.NextNodes.Add(part);
                part.ExecutionLevel = Math.Max(part.ExecutionLevel, parent.ExecutionLevel + 1);
            }

            if (part.PreviousNodes.Count == 0) result.RootNodes.Add(part);
            if (!result.ExecutionLevels.TryGetValue(part.ExecutionLevel, out var level))
                result.ExecutionLevels[part.ExecutionLevel] = level = new();
            level.Add(part);
            result.MaxParallelism = Math.Max(result.MaxParallelism, level.Count);
            result.Nodes.Add(part);

            void AddInput(TensorEdge input)
            {
                if (input.Producer >= start || !feeds.Add(input.Id)) return;
                if (input.Producer == TensorEdge.Weight)
                {
                    part.WeightNames.Add(input.Name);
                    return;
                }
                part.InputNames.Add(input.Name);
                if (input.Producer >= 0) predecessors.Add(owners[input.Producer]);
            }
        }
        result.LeafNodes.Add(result.Nodes[^1]);
        return result;
    }

    internal InvalidOperationException NoPlan() => new(
        $"No valid ONNX partition found within {budget.Ceiling} memory bytes, {budget.WireCeiling} model bytes " +
        $"and {budget.Limits.TensorBytes} input or output bytes per stage for " +
        (requested == 0 ? $"up to {budget.MaximumStages} stages." : $"{requested} requested stages."));
}
