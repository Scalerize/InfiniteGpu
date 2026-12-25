using InfiniteGPU.Compute.Planning;

internal static class PlacementTests
{
    internal static void Run()
    {
        var random = new Random(217);
        int trials = 0;
        for (int n = 1; n <= 10; n++)
        for (int count = 1; count <= n; count++)
        for (int run = 0; run < 10; run++)
        {
            var blocks = Enumerable.Range(0, n).Select(_ => new BlockFootprint(random.Next(0, 100), random.Next(1, 200))).ToArray();
            var workspace = Enumerable.Range(0, n).Select(_ => (long)random.Next(90)).ToArray();
            var network = new PipelineNetwork(PipelineFamily.Whole, 0, 1, 1, 1, 1);
            var layout = new PipelineLayout(network, blocks, new BlockFootprint(17, 91), 11);
            var plan = PipelinePlanner.PlaceBlocks(layout, 7, 200, count, 10, workspace);
            long optimal = Enumerate(0, count);
            if (plan.Length != count || plan.Max(s => s.MemoryBytes) != optimal + 35 ||
                plan.SelectMany(s => Enumerable.Range(s.Range.Start, s.Range.Count)).Where((v, i) => v != i).Any() ||
                plan.Sum(s => s.DownloadBytes) != blocks.Sum(b => b.Transfer) + 102 * count)
                throw new InvalidOperationException("Placement differs from exhaustive optimum.");
            var automatic = PipelinePlanner.PlaceBlocks(layout, 7, 200, 0, 10, workspace);
            if (automatic.Any(s => s.MemoryBytes > 200 && s.Range.Count > 1) &&
                !blocks.Where((b, i) => b.Resident + workspace[i] + 35 > 200).Any())
                throw new InvalidOperationException("Avoidable overcommit.");
            var ends = new long[n];
            long total = 0;
            for (int i = 0; i < n; ++i) ends[i] = total = checked(total + blocks[i].Transfer);
            var windows = WindowPlanner.Split(ends, count);
            long Payload(LayerRange range) => ends[range.End - 1] - (range.Start == 0 ? 0 : ends[range.Start - 1]);
            if (windows.Length != count || windows.Any(w => w.Count <= 0) || windows[0].Start != 0 ||
                windows[^1].End != n || windows.Zip(windows.Skip(1)).Any(pair => pair.First.End != pair.Second.Start) ||
                windows.Max(Payload) != BestWindows(0, count))
                throw new InvalidOperationException("Window split is not the optimal contiguous cover.");

            long BestWindows(int start, int left)
            {
                if (left == 1) return Payload(new(start, n - start));
                long best = long.MaxValue;
                for (int end = start + 1; end <= n - left + 1; ++end)
                    best = Math.Min(best, Math.Max(Payload(new(start, end - start)), BestWindows(end, left - 1)));
                return best;
            }
            if (count >= 3)
            {
                var parallel = PipelinePlanner.PlaceBlocks(layout, 7, long.MaxValue, count, 10, workspace, true);
                if (parallel[0].Range != new LayerRange(0, 1) || parallel[^1].Range != new LayerRange(n - 1, 1) ||
                    parallel.Length != count || parallel.Sum(p => p.DownloadBytes) != plan.Sum(p => p.DownloadBytes))
                    throw new InvalidOperationException("Serial work remained outside independent windows.");
                var limited = PipelinePlanner.PlaceBlocks(layout, 7, optimal + 35, count, 10, workspace, true);
                if (limited.Any(p => p.MemoryBytes > optimal + 35))
                    throw new InvalidOperationException("Window split exceeded a feasible worker budget.");
            }
            trials++;
            long Enumerate(int first, int left)
            {
                if (left == 1) return blocks[first..].Sum(b => b.Resident) + workspace[first..].Max();
                long best = long.MaxValue, memory = 0, peak = 0;
                for (int i = first; i <= n - left; i++)
                {
                    memory += blocks[i].Resident;
                    peak = Math.Max(peak, workspace[i]);
                    best = Math.Min(best, Math.Max(memory + peak, Enumerate(i + 1, left - 1)));
                }
                return best;
            }
        }
        foreach (long[] bad in new long[][] { [], [0], [1, 1], [1, 3, 2], [-3] })
        {
            try
            {
                WindowPlanner.Split(bad, 2);
                throw new InvalidOperationException("Invalid window boundaries accepted.");
            }
            catch (ArgumentException) { }
        }
        if (WindowPlanner.Split([1, 2, long.MaxValue], 100).Length != 3)
            throw new InvalidOperationException("Too many parts for a short signal.");
        Console.WriteLine($"PASS {trials} exhaustive variable-weight placements and independent activation splits.");
    }
}
