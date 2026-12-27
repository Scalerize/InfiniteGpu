using System;

namespace InfiniteGPU.Desktop.Services.Partitioning;

internal sealed partial class StagePlanner
{
    // One forward and one reverse pass score every boundary. Shrinking a suffix
    // can pin a large activation as an input, so choosing the longest feasible
    // prefix does not suffice. The liveness index keeps the search O(n log n).
    private double[] TerminalCosts()
    {
        int n = graph.Nodes.Length;
        var costs = new double[n];
        Array.Fill(costs, double.PositiveInfinity);
        _window.StartSuffix();
        for (int start = n - 1; start > 0; start--)
        {
            if ((start & 255) == 0) token.ThrowIfCancellationRequested();
            _window.Prepend();
            if (!graph.CanCut[start]) continue;
            int eligible = budget.Eligible(_window);
            if (eligible > 0) costs[start] = Cost(eligible);
        }
        return costs;
    }

    private int BestPair(double[] tail)
    {
        int best = 0;
        double minimum = double.PositiveInfinity;
        _window.Start(0);
        int cursor = 0;
        for (int end = 1; end < tail.Length; end++)
        {
            if (!Advance(ref cursor, end)) break;
            if (!_window.HasOutput || !double.IsFinite(tail[end])) continue;
            int eligible = budget.Eligible(_window);
            if (eligible == 0) continue;
            double candidate = Cost(eligible) + tail[end];
            if (candidate >= minimum) continue;
            best = end;
            minimum = candidate;
        }
        return best;
    }

    private double Cost(int eligible)
    {
        // Dimensionless work variance plus the fraction of total activation
        // volume crossing machines. Prefer stages that more devices can run.
        double fraction = _window.Work / Math.Max(1, graph.TotalWork);
        double cost = fraction * fraction * budget.Count / eligible + _window.FeedBytes / Math.Max(1, graph.ActivationVolume);
        if (requested != 0) return cost;
        // Balance automatic cuts by resource pressure as well as work. Charging
        // each serialized byte also discourages repeated use of a shared weight.
        return cost + fraction * _window.Required / budget.Ceiling + (double)_window.WireBytes / budget.WireCeiling;
    }
}
