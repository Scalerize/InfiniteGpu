namespace InfiniteGPU.Compute.Planning;

public sealed partial class DevicePlanner
{
    public const int DefaultWindowSearchSteps = 65536;

    private readonly record struct WindowCut(int Start, Int128 Saved, Int128 Wire, long Peak)
    {
        public bool Improves(WindowCut other) => Saved > other.Saved || Saved == other.Saved &&
            (Wire < other.Wire || Wire == other.Wire && Peak < other.Peak);
    }

    // Each endpoint keeps a Pareto frontier, ordered by strictly increasing traffic and
    // work saved. A cheaper prefix with less parallelism may leave room for a better suffix.
    // Once we visit an endpoint its labels become immutable, so predecessors can be shared.
    private sealed class WindowRoute(WindowCut cost, WindowRoute? previous, WindowRoute? next)
    {
        public WindowCut Cost = cost;
        public WindowRoute? Previous = previous;
        public WindowRoute? Next = next;

        public static bool Insert(ref WindowRoute? head, WindowCut path, WindowRoute parent, ref int remaining)
        {
            ref WindowRoute? slot = ref head;
            while (slot != null && slot.Cost.Wire < path.Wire)
            {
                if (--remaining < 0) return false;
                if (slot.Cost.Saved >= path.Saved) return true;
                slot = ref slot.Next;
            }
            if (slot == null || slot.Cost.Saved > path.Saved && slot.Cost.Wire > path.Wire)
            {
                slot = new(path, parent, slot);
                return true;
            }
            if (slot.Cost.Wire == path.Wire && !path.Improves(slot.Cost)) return true;

            // Finish scanning before committing the change. If the search budget
            // expires here, even the terminal frontier must still be in order.
            var next = slot.Next;
            while (next != null && next.Cost.Saved <= path.Saved)
            {
                if (--remaining < 0) return false;
                next = next.Next;
            }
            slot.Cost = path;
            slot.Previous = parent;
            slot.Next = next;
            return true;
        }
    }

    // One forward sweep of the contiguous ranges for all feasible placements. The approximate
    // work of a wave is the volume of weights traversed, including projections read from disk.
    // The first stage prepares the input; the last joins it unless a decoder owns the join.
    private TiledPlan OptimizeWindows(TiledPlan original, int windows, Func<int, long?>? transferBytes, int steps)
    {
        int n = layout.Blocks.Length, count = original.Stages.Length;
        int width = n - count + 1;
        if (width <= 1 || (long)n * width > steps || (long)(count - 2) * width * (width + 1) / 2 > steps)
            return original;

        // An unavailable boundary cannot justify moving a cut. Never return a result that
        // trades additional activation traffic for estimated savings on the same weights.
        var wire = new long?[n + 1];
        long cheapest = long.MaxValue;
        for (int i = 1; i < n; i++)
        {
            wire[i] = transferBytes == null ? 0 : transferBytes(i - 1);
            if (wire[i] < 0) throw new ArgumentOutOfRangeException(nameof(transferBytes));
            if (wire[i] is { } bytes) cheapest = Math.Min(cheapest, bytes);
        }
        wire[n] = 0;
        var load = new Int128[n + 1];
        for (int i = 0; i < n; i++)
            load[i + 1] = load[i] + Math.Max(layout.Blocks[i].Resident, layout.Blocks[i].Transfer);

        WindowCut baseline = default;
        foreach (var placement in original.Stages)
        {
            var stage = placement.Stage;
            if (wire[stage.Range.End] == null) return original;
            baseline = Extend(baseline, stage, Copies(stage));
        }
        int capacity = Math.Min(windows, devices.Length);
        if (baseline.Saved == (load[n - layout.SerialTail] - load[1]) * SavedWaves(capacity) &&
            baseline.Wire == (Int128)cheapest * (count - 1)) return original;

        // State [k,r] ends at k+r. Every remaining stage still needs at least one block.
        var best = new WindowRoute?[count + 1, width];
        best[0, 0] = new(default, null, null);
        for (int start = 0; start < n; start++)
        {
            if (wire[start] == null && start != 0) continue;
            BlockFootprint weights = default;
            long peak = 0;
            for (int end = start + 1; end <= Math.Min(n, start + width); end++)
            {
                weights += layout.Blocks[end - 1];
                peak = Math.Max(peak, workspace[end - 1]);
                if (wire[end] == null) continue;
                int first = end == n ? count - 1 : Math.Max(0, end - width);
                int last = Math.Min(start, end == n ? count - 1 : count - 2);
                if (first > last) continue;
                var stage = Measure(start, end, weights, peak);
                if (stage.DownloadBytes <= layout.MetadataBytes) continue;
                int copies = Copies(stage);
                if (copies == 0) break;
                for (int k = first; k <= last; k++)
                {
                    int remainingCuts = Math.Max(0, count - k - 2);
                    var required = (Int128)cheapest * remainingCuts;
                    for (var prefix = best[k, start - k]; prefix != null; prefix = prefix.Next)
                    {
                        if (--steps < 0) return Finish();
                        var path = Extend(prefix.Cost, stage, copies);
                        if (path.Wire + required > baseline.Wire) break;
                        if (!WindowRoute.Insert(ref best[k + 1, end - k - 1], path, prefix, ref steps))
                            return Finish();
                    }
                }
            }
        }

        return Finish();

        TiledPlan Finish()
        {
            var winner = best[count, width - 1];
            if (winner == null) return original;
            while (winner.Next != null) winner = winner.Next;
            if (winner.Cost.Saved < baseline.Saved ||
                winner.Cost.Saved == baseline.Saved && winner.Cost.Wire >= baseline.Wire) return original;
            var result = new BlockStage[count];
            int stop = n;
            for (int k = count; k > 0; k--)
            {
                int from = winner.Cost.Start;
                result[k - 1] = Measure(from, stop);
                stop = from;
                winner = winner.Previous!;
            }
            return original with { Stages = Assign(result, windows) };
        }

        int SavedWaves(int copies) => windows - 1 - (windows - 1) / copies;

        WindowCut Extend(WindowCut prefix, BlockStage stage, int copies)
        {
            int start = stage.Range.Start, end = stage.Range.End;
            return new(start, prefix.Saved + (load[end] - load[start]) * SavedWaves(copies),
                prefix.Wire + wire[end]!.Value, Math.Max(prefix.Peak, stage.MemoryBytes));
        }

        int Copies(BlockStage stage)
        {
            int desired = stage.Range.Start == 0 || stage.Range.End > n - layout.SerialTail ? 1 : windows;
            int eligible = 0;
            long disk = Disk(stage);
            foreach (var pc in devices)
                if (pc.Fits(stage.MemoryBytes, disk) && ++eligible == desired) break;
            return eligible;
        }
    }
}
