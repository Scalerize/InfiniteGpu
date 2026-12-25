using System.Text.Json;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;

internal static partial class AxialImageChecks
{
    private static void VerifyProjectionBatches()
    {
        foreach (int length in new[] { 1, 2, 17, 196, 197, 257, 2048, 8191, 8192, 8193 })
        foreach (int capacity in new[] { 1, 2, 3, 5, 16, 31, 64, 256, 511, 1217, 1922, 6490, 8192, int.MaxValue })
        {
            var batches = new ProjectionBatches(length, capacity);
            var fixedRows = new ProjectionBatches(length, capacity, balance: false);
            Require(batches.Count == fixedRows.Count, "Balancing changed the number of products.");
            int previous = 0, smallest = int.MaxValue, largest = 0;
            for (int i = 0; i < batches.Count; i++)
            {
                var (start, rows) = batches[i];
                int original = i * capacity;
                Require(fixedRows[i] == (original, Math.Min(capacity, length - original)), "Fixed projection schedule changed.");
                Require(start == previous && rows >= 1 && rows <= capacity, "Invalid projection row range.");
                smallest = Math.Min(smallest, rows);
                largest = Math.Max(largest, rows);
                previous = checked(start + rows);
            }
            Require(previous == length && largest - smallest <= 1 &&
                batches.Count == (length + (long)capacity - 1) / capacity, "Unbalanced projection batches.");
        }
        var maximum = new ProjectionBatches(int.MaxValue, 1);
        Require(maximum.Count == int.MaxValue && maximum[int.MaxValue - 1] == (int.MaxValue - 1, 1),
            "Large projection batches overflowed.");
        Console.WriteLine("PASS 141 projection schedules, exact coverage at the same memory and product limits.");
    }

    // Measure real checkpoints without creating a sparse placeholder or touching any
    // tensor payload. Header is the original safetensors JSON, without its 8-byte length.
    private static void Budget(string snapshot, string header, long bytes)
    {
        const long mib = 1 << 20;
        const int pixels = 640 * 480;
        const long input = 128 * 1024;
        var index = new Dictionary<string, WeightSlice>(StringComparer.Ordinal);
        SafeTensorArchive.ParseHeader(index, "model.safetensors", File.ReadAllBytes(header), bytes);
        var description = File.ReadAllBytes(Path.Combine(snapshot, "config.json"));
        using var config = JsonDocument.Parse(description);
        var raw = index.Values.ToArray();
        var model = TensorSchema.Bind(config.RootElement, raw).Network;
        var layout = model.Measure(raw, description.Length);
        int tile = Math.Min(1024, model.Positions);
        var workspace = Workspace(tile);
        var minimum = Workspace(1);
        Require(layout.Blocks.Length == workspace.Length && layout.Blocks.All(b => b.Transfer > 0),
            "The budget contains an unassigned block.");
        var largest = model.StageIndex(raw).Where(t => model.BlockFor(t.Name) != PipelineNetwork.Unused)
            .MaxBy(t => t.Length)!;
        Console.WriteLine($"{index.Count} raw tensors, {model.Blocks} blocks, {layout.Blocks.Sum(b => b.Transfer)} B, " +
            $"largest {largest.Name} {largest.Length} B, workspace max {workspace.Max() / (double)mib:F2} MiB " +
            $"at tile {tile} and {minimum.Max() / (double)mib:F2} MiB at tile 1.");
        foreach (var (a, b) in new[] { (1080, 1062), (512, 448), (384, 320), (320, 304) })
        {
            PipelineDevice Device(int ram) => new(Guid.NewGuid(), ram * mib, bytes, 10, 100, 1, false);
            var planner = new DevicePlanner(layout, 256 * mib, workspace, [Device(a), Device(b)], 0, 0);
            try
            {
                var budget = new GenerationBudget(model.Positions, 1, tile);
                var prior = planner.PlanWithTiles(0, 0, model.Blocks, 1, budget, Workspace);
                var plan = planner.PlanWithTiles(0, 0, model.Blocks, 1, budget, Workspace, Transfer);
                var stages = plan.Stages;
                Require(stages.Length > 0 && stages.All(s => s.Stage.MemoryBytes <= s.MemoryLimit) &&
                    stages.Sum(s => s.Stage.Range.Count) == model.Blocks, "Invalid placement.");
                long payload = stages.SkipLast(1).Sum(s => Transfer(s.Stage.Range.End - 1)!.Value);
                Console.WriteLine($"PASS budget {a}/{b} MiB, tile {plan.PrefillChunkTokens}, {stages.Length} " +
                    $"stages ({stages.Count(s => s.StreamFromBytes > 0)} streamed), {payload} B activation, " +
                    $"peak {stages.Max(s => s.Stage.MemoryBytes) / (double)mib:F2} MiB.");
                if (prior.Stages.Length == stages.Length || prior.PrefillChunkTokens != plan.PrefillChunkTokens) continue;
                var before = planner.Estimate(prior, model.Positions, Transfer)!.Value;
                var after = planner.Estimate(plan, model.Positions, Transfer)!.Value;
                int used = stages.Select(s => s.PreferredDevice).Distinct().Count();
                Require(after.Transferred < before.Transferred && after.Seconds < before.Seconds &&
                    prior.Stages.Select(s => s.PreferredDevice).Distinct().Count() <= used,
                    "Combining weight sections lost processing capacity.");
                Console.WriteLine($"  {used} workers, {prior.Stages.Length} -> {stages.Length} stages, " +
                    $"{before.Transferred} -> {after.Transferred} B; estimated service and transfer " +
                    $"{before.Seconds:F2}s -> {after.Seconds:F2}s.");
            }
            catch (StageCapacityException e)
            {
                Console.WriteLine($"Budget {a}/{b} MiB unavailable: {e.Message}");
            }
        }

        long[] Workspace(int rows) => model.Windows?.ImageWorkspace(input, pixels, rows, false) ??
            model.AxialImage?.Workspace(rows, input, pixels) ?? model.PatchImage?.Workspace(input, pixels, rows, false) ??
            model.PatchVideo?.Workspace(rows, input, pixels) ?? model.Mobile?.Workspace(input, pixels, tile: rows) ??
            model.ResidualImage?.Workspace(input, pixels) ?? model.DepthwiseImage?.Workspace(input, pixels, rows)
            ?? throw new InvalidDataException("This budget requires an image or video grid.");
        long? Transfer(int block) => model.Windows?.ImageTransferBytes(block) ?? model.AxialImage?.TransferBytes(block) ??
            model.PatchImage?.TransferBytes(block) ?? model.PatchVideo?.TransferBytes(block) ??
            model.Mobile?.TransferBytes(block) ?? model.ResidualImage?.TransferBytes(block) ??
            model.DepthwiseImage?.TransferBytes(block);
    }
}
