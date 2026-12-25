namespace InfiniteGPU.Compute.Planning;

internal readonly record struct ProjectionCost(int Block, long Bytes, long Columns)
{
    internal long Tile => Math.Min(Bytes, Math.Max(PipelinePlanner.ConversionBufferBytes, Columns * sizeof(float)));

    internal bool In(LayerRange range, PipelineNetwork network) => Block switch
    {
        PipelineNetwork.Shared => true,
        PipelineNetwork.BothEnds => range.Start <= network.TiedStart && network.TiedStart < range.End ||
            range.End == network.Blocks,
        _ => Block >= range.Start && Block < range.End
    };
}

public sealed partial class DevicePlanner
{
    /// <summary>Exhaust ordinary layer placement before trading repeated matrix reads for RAM.
    /// Keep transfer and disk costs intact. A disconnected queue cannot select a PC-specific policy.</summary>
    public DeviceStage[] PlanWithStreaming(long target, int requested, int maxStages, int windows,
        GenerationBudget? generation = null) =>
        Limit(target).PlanProjections(requested, maxStages, windows, generation);

    private DeviceStage[] PlanProjections(int requested, int maxStages, int windows, GenerationBudget? generation = null)
    {
        try { return PlanBlocks(requested, maxStages, windows, generation); }
        catch (InvalidOperationException e) when (e is StageCapacityException or StageLimitException &&
            devices.Length > 0 && (layout.Projections.Length > 0 || layout.Feedback != null))
        {
            if (generation is { } budget && RequiresTail(budget))
                return PlanFeedback(layout.Feedback!, budget, requested, maxStages, windows, stream: true);
            if (layout.Projections.Length == 0) throw;

            DeviceStage[] Place(long minimum)
            {
                var reduced = ReduceProjections(minimum, out var scratch);
                var fallback = new DevicePlanner(reduced, runtime, scratch, devices, scratchDisk, inputDisk);
                return fallback.PlanBlocks(requested, maxStages, windows, generation);
            }

            var sizes = layout.Projections.Select(p => p.Bytes).Distinct().Order().ToArray();
            var placements = Place(sizes[0]);
            // An oversized vocabulary should not force all following layers onto one disk.
            // With several PCs, keep the largest possible set of projections resident across
            // the chain. Retain the requested stage count when a more aggressive cut is needed.
            int low = 0, high = devices.Length > 1 ? sizes.Length - 1 : 0;
            while (low < high)
            {
                int mid = low + (high - low + 1) / 2;
                try
                {
                    var candidate = Place(sizes[mid]);
                    if (requested > 0 && candidate.Length > placements.Length)
                    {
                        high = mid - 1;
                        continue;
                    }
                    placements = candidate;
                    low = mid;
                }
                catch (InvalidOperationException error) when (error is StageCapacityException or StageLimitException)
                {
                    high = mid - 1;
                }
            }
            for (int i = 0; i < placements.Length; i++)
                placements[i] = RestoreProjections(placements[i], sizes[low]);
            return placements;
        }
    }

    private PipelineLayout ReduceProjections(long minimum, out long[] scratch)
    {
        var blocks = layout.Blocks.ToArray();
        var shared = layout.Shared;
        var tied = layout.Tied;
        var tiles = new long[blocks.Length];
        long sharedTile = 0;
        foreach (var matrix in layout.Projections)
        {
            if (matrix.Bytes < minimum) continue;
            BlockFootprint Remove(BlockFootprint cost) =>
                cost with { Resident = checked(cost.Resident - WithMargin(matrix.Bytes)) };
            void Reduce(int index)
            {
                blocks[index] = Remove(blocks[index]);
                tiles[index] = Math.Max(tiles[index], matrix.Tile);
            }
            switch (matrix.Block)
            {
                case PipelineNetwork.Shared:
                    shared = Remove(shared);
                    sharedTile = Math.Max(sharedTile, matrix.Tile);
                    break;
                case PipelineNetwork.BothEnds:
                    tied = Remove(tied);
                    Reduce(layout.Network.TiedStart);
                    Reduce(blocks.Length - 1);
                    break;
                default:
                    Reduce(matrix.Block);
                    break;
            }
        }
        // One projection executes at a time. Its tile is reused for every row group and layer.
        scratch = workspace.ToArray();
        for (int i = 0; i < scratch.Length; i++)
            scratch[i] = checked(scratch[i] + WithMargin(Math.Max(tiles[i], sharedTile)));
        return layout with { Blocks = blocks, Shared = shared, Tied = tied };
    }

    private long WithMargin(long bytes) =>
        checked(bytes + (long)(bytes * (decimal)layout.AllocationMarginPercent / 100));

    private DeviceStage RestoreProjections(DeviceStage placement, long minimum)
    {
        var stage = placement.Stage;
        var range = stage.Range;
        var normal = Measure(range.Start, range.End);
        long capacity = placement.MemoryLimit;
        if (normal.MemoryBytes <= capacity) return placement with { Stage = normal };

        // Preserve the smaller, frequently reused matrices. Equal sizes share one decision so a
        // lease needs only a byte threshold, never a list of model-specific parameter names.
        long memory = stage.MemoryBytes;
        var groups = layout.Projections.Where(p => p.Bytes >= minimum && p.In(range, layout.Network))
            .GroupBy(p => p.Bytes).OrderBy(g => g.Key);
        foreach (var group in groups)
        {
            long cost = checked(group.LongCount() * WithMargin(group.Key));
            if (cost > capacity - memory)
                return placement with { Stage = stage with { MemoryBytes = memory }, StreamFromBytes = group.Key };
            memory += cost;
        }
        throw new InvalidOperationException("Inconsistent matrix allocation estimate.");
    }
}
