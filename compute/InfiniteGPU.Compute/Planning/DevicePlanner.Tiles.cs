namespace InfiniteGPU.Compute.Planning;

public readonly record struct TiledPlan(DeviceStage[] Stages, int PrefillChunkTokens);
internal readonly record struct TileEstimate(double Seconds, long Transferred, long UncachedBytes);

public sealed partial class DevicePlanner
{
    /// <summary>Keep the largest feasible operation tile. Prefer resident matrices unless
    /// streaming removes boundaries and lowers the estimated cost. A null payload means that
    /// the boundary is unknown or unavailable, so it cannot justify a change of plan.</summary>
    public TiledPlan PlanWithTiles(long target, int requested, int maxStages, int windows,
        GenerationBudget generation, Func<int, long[]> workspaceFor, Func<int, long?>? transferBytes = null,
        int windowSearchSteps = DefaultWindowSearchSteps, long maximumTransfer = long.MaxValue)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(windowSearchSteps);
        if (RequiresCompatibility)
            return Compatible(p => p.PlanWithTiles(target, requested, maxStages, windows, generation,
                workspaceFor, transferBytes, windowSearchSteps, maximumTransfer));
        var rawTransfer = transferBytes;
        var planner = Limit(target).Boundaries(maximumTransfer, ref transferBytes);
        TiledPlan plan;
        try { plan = planner.SelectTile(requested, maxStages, windows, generation, workspaceFor, transferBytes); }
        catch (InvalidOperationException failure) when (failure is StageCapacityException or StageLimitException)
        {
            if (planner.TensorPlan(maxStages, windows, generation, workspaceFor, rawTransfer, maximumTransfer)
                is { } split) return split;
            throw;
        }
        if (plan.Stages.Any(s => s.StreamFromBytes > 0) &&
            planner.TensorPlan(maxStages, windows, generation, workspaceFor, rawTransfer, maximumTransfer)
                is { } partial && planner.PreferSections(plan, partial, generation.PromptTokens, rawTransfer))
            return partial;
        if (windows == 1 && transferBytes != null && plan.Stages.Length > 1 &&
            devices.Length > 0 && plan.Stages.All(s => s.StreamFromBytes == 0))
        {
            if (requested == 0 && plan.Stages.Length > 2)
            {
                if (plan.PrefillChunkTokens != generation.PrefillChunkTokens)
                    planner = planner.WithWorkspace(workspaceFor(plan.PrefillChunkTokens));
                plan = planner.Consolidate(plan, generation.PromptTokens, transferBytes);
            }
            return planner.ShareReleasedStages(plan, generation.PromptTokens, transferBytes);
        }
        if (windowSearchSteps == 0 || windows <= 1 || devices.Length < 2 || plan.Stages.Length <= 1 + layout.SerialTail ||
            RequiresTail(generation) || plan.Stages.Any(s => s.StreamFromBytes != 0)) return plan;
        if (plan.PrefillChunkTokens != generation.PrefillChunkTokens)
            planner = planner.WithWorkspace(workspaceFor(plan.PrefillChunkTokens));
        return planner.OptimizeWindows(plan, windows, transferBytes, windowSearchSteps);
    }

    private DevicePlanner WithWorkspace(long[] scratch) => new(layout, runtime, scratch, devices, scratchDisk, inputDisk);

    private TiledPlan SelectTile(int requested, int maxStages, int windows, GenerationBudget generation,
        Func<int, long[]> workspaceFor, Func<int, long?>? transferBytes)
    {
        int maximum = generation.PrefillChunkTokens;
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximum);
        if (devices.Length == 0)
            return new(PlanProjections(requested, maxStages, windows, generation), maximum);
        try { return new(PlanResident(requested, maxStages, windows, generation), maximum); }
        catch (InvalidOperationException failure) when (Capacity(failure))
        {
            if (maximum == 1)
                return new(PlanProjections(requested, maxStages, windows, generation), maximum);
            var smallest = workspaceFor(1);
            if (layout.Feedback == null && workspace.AsSpan().SequenceEqual(smallest))
                return new(PlanProjections(requested, maxStages, windows, generation), maximum);
            TiledPlan resident;
            try { resident = Largest(Place(1, false), false); }
            catch (InvalidOperationException compact) when (Capacity(compact))
            {
                if (layout.Projections.Length == 0 && !RequiresTail(generation)) throw;
                return Streamed(1);
            }
            if (transferBytes == null || windows > 1 || layout.Feedback != null || layout.Projections.Length == 0 ||
                resident.Stages.Length <= Math.Max(1, requested) || generation.PromptTokens <= resident.PrefillChunkTokens)
                return resident;
            try
            {
                var alternative = Streamed(resident.PrefillChunkTokens + 1);
                if (alternative.Stages.Length < resident.Stages.Length && alternative.Stages.Length >= requested &&
                    Cheaper(resident, alternative, generation.PromptTokens, transferBytes)) return alternative;
            }
            catch (InvalidOperationException streamed) when (Capacity(streamed))
            {
                // Larger tiles may require more storage or RAM even with every projection streamed.
            }
            return resident;

            TiledPlan Streamed(int minimum)
            {
                try { return Place(maximum, true); }
                catch (InvalidOperationException streamed) when (Capacity(streamed) && minimum < maximum)
                {
                    return Largest(Place(minimum, true), true);
                }
            }

            TiledPlan Place(int tile, bool stream)
            {
                var planner = tile == maximum ? this : WithWorkspace(tile == 1 ? smallest : workspaceFor(tile));
                var budget = generation with { PrefillChunkTokens = tile };
                return new(stream ? planner.PlanProjections(requested, maxStages, windows, budget)
                    : planner.PlanResident(requested, maxStages, windows, budget), tile);
            }

            TiledPlan Largest(TiledPlan best, bool stream)
            {
                int low = best.PrefillChunkTokens + 1, high = maximum - 1;
                while (low <= high)
                {
                    int mid = low + (high - low) / 2;
                    try
                    {
                        best = Place(mid, stream);
                        low = mid + 1;
                    }
                    catch (InvalidOperationException error) when (Capacity(error)) { high = mid - 1; }
                }
                return best;
            }
        }

        static bool Capacity(InvalidOperationException e) => e is StageCapacityException or StageLimitException;
    }

    private bool Cheaper(TiledPlan resident, TiledPlan alternative, int tokens, Func<int, long?> transferBytes)
    {
        var current = Estimate(resident, tokens, transferBytes);
        var proposed = Estimate(alternative, tokens, transferBytes);
        return current is { } a && proposed is { } b && b.Transferred <= a.Transferred && b.Seconds < a.Seconds;
    }

    internal TileEstimate? Estimate(TiledPlan plan, int tokens, Func<int, long?> transferBytes)
    {
        double seconds = 0;
        long traffic = 0, uncached = 0;
        int passes = 1 + (tokens - 1) / plan.PrefillChunkTokens;
        PipelineDevice? previous = null;
        LayerRange prior = default;
        foreach (var placement in plan.Stages)
        {
            int index = Array.FindIndex(devices, d => d.Id == placement.PreferredDevice);
            if (index < 0) return null;
            var pc = devices[index];
            var stage = placement.Stage;
            if (!pc.Cached)
            {
                if (stage.DownloadBytes > long.MaxValue - uncached) return null;
                uncached += stage.DownloadBytes;
            }
            seconds += pc.ServiceTime(stage);
            if (previous is { } upstream)
            {
                var boundary = transferBytes(prior.End - 1);
                long bytes = prior.Section is { } last && !last.Operator(layout.Network.PairedAttention(prior.Start)).Ends
                    ? SectionTransfer(layout.Network, new(tokens, 1, plan.PrefillChunkTokens), boundary)
                    : boundary ?? 0;
                if (bytes <= 0 || bytes > long.MaxValue - traffic) return null;
                traffic += bytes;
                seconds += bytes / (125000 * Math.Max(.01, upstream.NetworkMbps)) +
                    bytes / (125000 * Math.Max(.01, pc.NetworkMbps));
            }
            // Estimate local matrix traffic separately from the one-time download. A
            // streamed pass fills the row buffer before multiplication. For a resident
            // matrix the first read is already represented by the stage service cost.
            double local = 0;
            if (stage.Range.Section is { } section)
                local = layout.TensorBytes(stage.Range.Start, section).Resident * (passes - 1d);
            else foreach (var matrix in layout.Projections)
            {
                if (!matrix.In(stage.Range, layout.Network)) continue;
                bool stream = placement.StreamFromBytes > 0 && matrix.Bytes >= placement.StreamFromBytes;
                local += matrix.Bytes * (stream ? 2d * passes : passes - 1d);
            }
            seconds += local / (Math.Max(.1, pc.Bandwidth) * 1e9);
            previous = pc;
            prior = stage.Range;
        }
        return new(seconds, traffic, uncached);
    }
}
