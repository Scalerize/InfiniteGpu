using System;

namespace InfiniteGPU.Desktop.Services.Partitioning;

internal sealed partial class StagePlanner
{
    // Earliest possible cut with k stages left. The terminal stage is known
    // exactly. To reach the previous bound, at least one stage must cover the
    // intervening operators, even if it actually ends further to the right.
    private int[]? EarliestStarts(int[] cuts, double[] tail, int limit)
    {
        int terminal = Array.FindIndex(tail, double.IsFinite);
        if (terminal < 0) return null;
        var earliest = new int[limit + 1];
        earliest[0] = cuts.Length - 1;
        earliest[1] = Array.BinarySearch(cuts, terminal);
        var seen = new int[graph.ValueCount];
        for (int left = 2; left <= limit; left++)
        {
            token.ThrowIfCancellationRequested();
            int end = earliest[left - 1];
            if (end == 0) break;
            int first = end;
            long pinned = 0, peak = 0, serialized = graph.GraphHeaderBytes;
            while (first > 0)
            {
                checked
                {
                    for (int i = cuts[first] - 1; i >= cuts[first - 1]; i--)
                    {
                        if ((i & 255) == 0) token.ThrowIfCancellationRequested();
                        var node = graph.Nodes[i];
                        serialized += node.WireBytes;
                        pinned += node.ExtraMemory;
                        long live = 0;
                        // All operands coexist with the newly allocated outputs.
                        // A shared initializer or input is pinned only once.
                        foreach (var input in node.Inputs)
                        {
                            if (input.Producer >= 0) live += input.Bytes;
                            if (seen[input.Id] == left) continue;
                            seen[input.Id] = left;
                            if (input.Producer < 0) pinned += input.Bytes;
                            serialized += input.SerializedBytes;
                        }
                        foreach (var output in node.Outputs)
                        {
                            live += output.Bytes;
                            if (seen[output.Id] != left) serialized += output.SerializedBytes;
                        }
                        peak = Math.Max(peak, live);
                    }
                    long wire = graph.HeaderBytes + OnnxWeights.WireBytes(serialized);
                    if (budget.Eligible(wire + pinned + peak, wire) == 0) break;
                }
                first--;
            }
            if (first == end) return null;
            earliest[left] = first;
        }
        return earliest[limit] == 0 ? earliest : null;
    }
}
