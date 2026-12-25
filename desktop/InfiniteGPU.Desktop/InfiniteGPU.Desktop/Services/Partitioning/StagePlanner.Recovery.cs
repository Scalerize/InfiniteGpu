using System;
using System.Collections;
using System.Collections.Generic;

namespace InfiniteGPU.Desktop.Services.Partitioning;

internal sealed partial class StagePlanner
{
    private readonly record struct CutRange(int First, int Last);

    // Large graphs use a sparse latency table. Missing a cut in that table
    // is never a proof of insufficient resources. Visit the remaining legal
    // cuts lazily, sharing failed suffixes across all candidate stage counts.
    private int[]? Recover(int[] cuts, double[] tail, int limit)
    {
        var earliest = EarliestStarts(cuts, tail, limit);
        if (earliest == null) return null;
        var rejected = new BitArray?[limit + 1];
        var alternatives = new List<CutRange>?[limit + 1];
        var path = new int[limit + 1];
        int minimum = requested != 0 ? requested : Math.Max(3, Array.IndexOf(earliest, 0));
        for (int count = minimum; count <= limit; count++)
        {
            path[count] = graph.Nodes.Length;
            if (Visit(0, 0, count)) return path[..(count + 1)];
        }
        return null;

        bool Visit(int origin, int depth, int left)
        {
            token.ThrowIfCancellationRequested();
            var failed = rejected[left] ??= new BitArray(cuts.Length);
            if (failed[origin]) return false;
            int from = Math.Max(origin + 1, earliest[left - 1]);
            int until = cuts.Length - left;
            int cursor = cuts[origin];
            _window.Start(cursor);
            var choices = alternatives[left] ??= [];
            choices.Clear();
            double best = double.PositiveInfinity;
            for (int j = from; j <= until; j++)
            {
                if (!Advance(ref cursor, cuts[j])) break;
                if (!_window.HasOutput || rejected[left - 1]?[j] == true) continue;
                int eligible = budget.Eligible(_window.Required, _window.WireBytes);
                if (eligible == 0) continue;
                if (left == 2)
                {
                    double score = Cost(eligible) + tail[cuts[j]];
                    if (score >= best) continue;
                    best = score;
                    path[depth + 1] = cuts[j];
                    continue;
                }
                if (choices.Count > 0 && choices[^1].Last == j - 1)
                    choices[^1] = new(choices[^1].First, j);
                else choices.Add(new(j, j));
            }
            if (double.IsFinite(best)) return true;

            for (int i = choices.Count - 1; i >= 0; i--)
            {
                var range = choices[i];
                for (int j = range.Last; j >= range.First; j--)
                {
                    path[depth + 1] = cuts[j];
                    if (Visit(j, depth + 1, left - 1)) return true;
                }
            }
            failed[origin] = true;
            return false;
        }
    }
}
