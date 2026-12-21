using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace InfiniteGPU.Desktop.Services.Partitioning;

/// <summary>
/// Contiguous topological intervals ensure an acyclic quotient graph even with residual connections.
/// The dynamic program scores actual imported tensors once per destination, not once per graph edge.
/// </summary>
internal sealed class StagePlanner(OnnxGraph graph, long budget, int requested, CancellationToken token)
{
    internal const int MaxStages = 256;
    private const int MaxCuts = 1024;
    private readonly StageWindow _window = new(graph);
    private readonly record struct Path(int Count, int Previous, double Cost);

    public PartitionGraph Plan(long sourceBytes)
    {
        if (budget <= 0) throw new ArgumentOutOfRangeException(nameof(budget));
        if (requested is < 0 or > MaxStages) throw new ArgumentOutOfRangeException(nameof(requested));
        int n = graph.Nodes.Length;
        _window.Measure(0, n);
        bool original = !graph.Weights.HasExternal && sourceBytes <= Array.MaxLength;
        if (original) _window.IncludeOriginalFeeds();
        long wholeSize = original ? sourceBytes : _window.WireBytes;
        long whole = _window.RequiredFor(wholeSize);
        if (requested <= 1 && whole <= budget && wholeSize <= Array.MaxLength)
            return Build([0, n], whole, original);
        if (n == 0 || requested == 1) throw NoPlan();
        if (n < requested) throw NoPlan();

        var cuts = Candidates();
        if (cuts.Length <= requested) throw NoPlan();
        int width = requested == 0 ? 1 : requested + 1;
        var paths = new Path[checked(cuts.Length * width)];
        var totalWork = Math.Max(1, graph.TotalWork);
        var totalActivations = Math.Max(1, graph.ActivationVolume);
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
                if (!_window.HasOutput || _window.Required > budget) continue;

                // Dimensionless work variance term + proportion of available activation volume
                // crossing the network. Cached model weights do not incur a per-run transfer.
                double fraction = _window.Work / totalWork;
                double cost = fraction * fraction + _window.FeedBytes / totalActivations;
                int minimum = requested == 0 ? 0 : Math.Max(firstDepth, requested - (cuts.Length - j));
                for (int depth = minimum; depth <= lastDepth; depth++)
                {
                    var previous = paths[origin + depth];
                    if (i != 0 && previous.Count == 0 || previous.Count >= MaxStages) continue;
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
        if (stages == 0) throw NoPlan();
        var boundaries = new int[stages + 1];
        for (int depth = stages; depth > 0; depth--)
        {
            boundaries[depth] = cuts[last];
            last = paths[last * width + (requested == 0 ? 0 : depth)].Previous;
        }
        return Build(boundaries, whole, false);
    }

    private bool Advance(ref int cursor, int end)
    {
        while (cursor < end)
        {
            if ((cursor & 255) == 0) token.ThrowIfCancellationRequested();
            _window.Append(cursor++);
            // The final copy may shrink as later operators consume large intermediates.
            // Only the monotone lower bound is safe to use for early termination.
            if (_window.WireBytes > Array.MaxLength || _window.MinimumRequired > budget)
                return false;
        }
        if (end == graph.Nodes.Length) _window.Finish();
        return _window.WireBytes <= Array.MaxLength && _window.MinimumRequired <= budget;
    }

    private int[] Candidates()
    {
        int n = graph.Nodes.Length;
        var allowed = new List<int>();
        for (int i = 0; i <= n; i++)
            if (graph.CanCut[i]) allowed.Add(i);
        if (allowed.Count <= MaxCuts) return allowed.ToArray();

        // Bound path memory and the number of rescans on very large graphs. Retain capacity
        // anchors, roughly uniform opportunities, and the cheapest seam in each bucket.
        var anchors = new SortedSet<int> { 0, n };
        int cursor = 0;
        for (int i = 0; i < MaxStages && cursor < n; i++)
        {
            _window.Start(cursor);
            int best = cursor;
            int start = allowed.BinarySearch(cursor);
            for (int j = start + 1; j < allowed.Count; j++)
            {
                if (!Advance(ref cursor, allowed[j])) break;
                if (_window.HasOutput && _window.Required <= budget) best = cursor;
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
            int from = 1 + (int)((long)b * (allowed.Count - 2) / bins);
            int until = 1 + (int)((long)(b + 1) * (allowed.Count - 2) / bins);
            int best = allowed[from];
            for (int j = from + 1; j < until; j++)
                if (crossing[allowed[j]] < crossing[best]) best = allowed[j];
            anchors.Add(best);
            anchors.Add(allowed[(from + until) / 2]);
        }
        return anchors.ToArray();
    }

    private PartitionGraph Build(int[] boundaries, long whole, bool original)
    {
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
                TransferBytes = _window.TransferBytes, SerializedBytes = _window.WireBytes,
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

    private InvalidOperationException NoPlan() => new(
        $"No valid ONNX partition found under {budget} bytes per stage for " +
        (requested == 0 ? $"up to {MaxStages} stages." : $"{requested} requested stages."));
}
