namespace InfiniteGPU.Compute.Planning;

/// <summary>One convolution group and its partial output share one FP32 buffer budget.
/// If even one channel would cost more than the filter, write the full result directly.</summary>
public readonly record struct FilterTile(int Channels, long ScratchBytes)
{
    public static FilterTile Select(int channels, long columns, long planeElements)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(channels);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(columns);
        ArgumentOutOfRangeException.ThrowIfNegative(planeElements);
        const int elements = PipelinePlanner.ConversionBufferBytes / sizeof(float);
        long filter = checked(channels * columns), channel = checked(columns + planeElements);
        long budget = Math.Min(filter, Math.Max(elements, channel));
        return new(budget == filter ? channels : (int)(budget / channel), checked(budget * sizeof(float)));
    }
}

internal readonly record struct ProjectionCost(int Block, long Bytes, long Columns, bool Extended = false, int Filters = 0)
{
    internal long Tile => Math.Min(Bytes, Math.Max(PipelinePlanner.ConversionBufferBytes, Columns * sizeof(float)));

    // The workspace includes the complete output and bounds the size of one plane.
    internal long Scratch(long workspace) => Filters == 0 ? Tile :
        FilterTile.Select(Filters, Columns, workspace / Filters / sizeof(float)).ScratchBytes;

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
        RequiresCompatibility ? Compatible(p => p.PlanWithStreaming(target, requested, maxStages, windows, generation)) :
            Limit(target).PlanProjections(requested, maxStages, windows, generation);

    private bool RequiresCompatibility => devices.Any(d => !d.SupportsTensorSections && d.Id != Guid.Empty)
        && layout.Projections.Any(p => p.Extended);

    // Old clients can still run ordinary jobs, including their original streaming
    // paths. Only reduce the reservation for additional operators on capable PCs.
    private T Compatible<T>(Func<DevicePlanner, T> select)
    {
        var legacy = layout with { Projections = layout.Projections.Where(p => !p.Extended).ToArray() };
        try { return select(new(legacy, runtime, workspace, devices, scratchDisk, inputDisk)); }
        catch (InvalidOperationException failure) when (failure is StageCapacityException or StageLimitException)
        {
            var modern = Array.FindAll(devices, d => d.SupportsTensorSections || d.Id == Guid.Empty);
            if (modern.Length == 0) throw;
            return select(new(layout, runtime, workspace, modern, scratchDisk, inputDisk));
        }
    }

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

    /// <summary>Fit an already isolated interval to a smaller peer's reservation.
    /// This changes the matrix read threshold only. The caller must negotiate
    /// any requested extended streaming before distributing the resulting plan.</summary>
    public DeviceStage? FitProjectionBudget(DeviceStage placement, long capacity)
    {
        if (capacity <= 0) return null;
        var original = placement.Stage;
        if (original.MemoryBytes <= capacity) return placement with { MemoryLimit = capacity };
        var range = original.Range;
        if (range.Section != null) return null;
        long minimum = layout.Projections.Where(p => p.In(range, layout.Network))
            .Select(p => p.Bytes).DefaultIfEmpty().Min();
        if (minimum <= 0) return null;

        var reduced = ReduceProjections(minimum, out var scratch);
        var planner = new DevicePlanner(reduced, runtime, scratch, devices, scratchDisk, inputDisk);
        var streamed = planner.Measure(range.Start, range.End);
        if (streamed.MemoryBytes > capacity) return null;
        if (streamed.DownloadBytes != original.DownloadBytes)
            throw new InvalidDataException("A streamed interval must preserve the weight transfer.");
        return RestoreProjections(new(streamed, placement.PreferredDevice, capacity), minimum);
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
                tiles[index] = Math.Max(tiles[index], matrix.Scratch(workspace[index]));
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
                return placement with
                {
                    Stage = stage with { MemoryBytes = memory }, StreamFromBytes = group.Key,
                    ExtendedStreaming = layout.Projections.Any(p =>
                        p.Extended && p.Bytes >= group.Key && p.In(range, layout.Network))
                };
            memory += cost;
        }
        throw new InvalidOperationException("Inconsistent matrix allocation estimate.");
    }
}
