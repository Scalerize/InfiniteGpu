namespace InfiniteGPU.Compute.Planning;

public sealed partial class DevicePlanner
{
    // The original placement was chosen before releasing successive weight mappings.
    // Revisit device preferences only for the final tile and only if a new PC can help.
    // The ranges and the amount of data carried by each boundary remain identical.
    private TiledPlan ShareReleasedStages(TiledPlan current, int tokens, Func<int, long?> transferBytes)
    {
        var stages = current.Stages;
        if (devices.Length < 2 || layout.Shared != default || layout.Tied != default || layout.Feedback != null ||
            layout.Blocks.Length != layout.Network.Blocks || layout.Network.SequentialWeights().Length == 0 ||
            !stages.Any(s => s.Stage.Range.Count > 1)) return current;
        var assigned = stages.Select(s => s.PreferredDevice).ToHashSet();
        if (assigned.Count >= Math.Min(devices.Length, stages.Length) || assigned.Contains(null)) return current;

        var next = Assign(stages.Select(s => s.Stage).ToArray(), 1);
        var participants = next.Select(s => s.PreferredDevice).ToHashSet();
        if (participants.Contains(null) || !assigned.IsProperSubsetOf(participants) ||
            MaxAssigned(next) > MaxAssigned(stages)) return current;
        var candidate = current with { Stages = next };
        var before = Estimate(current, tokens, transferBytes);
        var after = Estimate(candidate, tokens, transferBytes);
        return before is { } a && after is { } b && b.Transferred == a.Transferred && b.Seconds <= a.Seconds &&
            b.UncachedBytes <= a.UncachedBytes ? candidate : current;
    }

    private static long MaxAssigned(DeviceStage[] plan) =>
        plan.GroupBy(s => s.PreferredDevice).Max(g => g.Sum(s => s.Stage.DownloadBytes));

    // For a single input, a boundary between consecutively opened weight
    // sections can require an entire activation round trip without freeing
    // any more RAM. Keep the same tile, devices and per-PC download ceiling.
    private TiledPlan Consolidate(TiledPlan current, int tokens, Func<int, long?> transferBytes)
    {
        if (layout.Shared != default || layout.Tied != default || layout.Feedback != null ||
            layout.Blocks.Length != layout.Network.Blocks ||
            layout.Network.SequentialWeights() is not { Length: > 0 } sequences) return current;
        var devicesUsed = current.Stages.Select(s => s.PreferredDevice).ToHashSet();
        int minimum = Math.Max(2, devicesUsed.Count);
        int limit = current.Stages.Length - 1;
        if (minimum > limit || devicesUsed.Contains(null) ||
            BalanceSequences(sequences, minimum, limit) is not { } stages) return current;
        var next = Assign(stages, 1);
        if (!devicesUsed.IsSubsetOf(next.Select(s => s.PreferredDevice)) ||
            MaxAssigned(next) > MaxAssigned(current.Stages)) return current;
        var proposed = new TiledPlan(next, current.PrefillChunkTokens);
        var before = Estimate(current, tokens, transferBytes);
        var after = Estimate(proposed, tokens, transferBytes);
        return before is { } a && after is { } b && b.Transferred < a.Transferred && b.Seconds < a.Seconds
            ? proposed : current;
    }

    private DeviceStage[] PlanResident(int requested, int maxStages, int windows, GenerationBudget generation)
    {
        // Sliced encoders, streamed projections and tied tensors have their own storage policy.
        if (windows != 1 || layout.Shared != default || layout.Tied != default || layout.Feedback != null ||
            layout.Network.SequentialWeights() is not { Length: > 0 } sequences || layout.Blocks.Length != layout.Network.Blocks)
            return PlanBlocks(requested, maxStages, windows, generation);
        try
        {
            var placements = PlanBlocks(requested, maxStages, windows, generation);
            // A one-stage job is sent without a partition. It keeps its original mapping.
            if (placements.Length == 1) return placements;
            // Preserve the cuts, downloads and preferences throughout tile selection.
            // Only the final plan may use newly eligible PCs at equal or lower cost.
            for (int i = 0; i < placements.Length; ++i)
            {
                var placement = placements[i];
                var range = placement.Stage.Range;
                var section = WeightSequence.StartingAt(sequences, range.Start);
                if (range.Count <= 1 || !section.Contains(range.End - 1)) continue;
                var cursor = new WeightSequence.Cursor(section);
                for (int block = range.Start; block < range.End; ++block)
                    cursor.Include(block, layout.Blocks[block]);
                long memory = checked(placement.Stage.MemoryBytes - cursor.Released);
                placements[i] = placement with { Stage = placement.Stage with { MemoryBytes = memory } };
            }
            return placements;
        }
        catch (StageLimitException)
        {
            // The sum of all layer weights was too conservative. Try the true lifetimes before
            // shrinking the operation tiles or rereading projections for every batch of rows.
            if (BalanceSequences(sequences, requested, maxStages) is not { } stages) throw;
            return Assign(stages, windows);
        }
    }

    private BlockStage[]? BalanceSequences(WeightSequence[] sequences, int requested, int maxStages)
    {
        var allowed = layout.AllowedEnds;
        int limit = Math.Min(maxStages, allowed?.Length ?? layout.Blocks.Length);
        if (limit < 2) return null;
        long capacity = devices.Max(device => device.MemoryBytes);
        int minimum = PackSequences(long.MaxValue, null);
        if (minimum > limit) return null;
        int count = requested > 0 ? Math.Min(limit, Math.Max(2, Math.Max(minimum, requested))) : limit;

        // A sequence can have a constant resident peak over many layers. Balance the
        // bytes served per stage instead of assigning the whole sequence to one PC.
        long low = layout.Blocks.Max(b => b.Transfer), high = layout.Blocks.Sum(b => b.Transfer);
        while (low < high)
        {
            long mid = low + (high - low) / 2;
            if (PackSequences(mid, null) <= count) high = mid;
            else low = mid + 1;
        }
        var stages = new BlockStage[count];
        return PackSequences(high, stages) == count ? stages : null;

        int PackSequences(long download, BlockStage[]? result)
        {
            int start = 0, used = 0;
            while (start < layout.Blocks.Length)
            {
                if (used == (result?.Length ?? limit)) return int.MaxValue;
                int remaining = result == null ? 0 : result.Length - used - 1;
                int end = allowed == null ? layout.Blocks.Length - remaining : allowed[^(remaining + 1)];
                var cursor = new WeightSequence.Cursor(WeightSequence.StartingAt(sequences, start));
                long peak = 0;
                BlockStage last = default;
                for (int next = start; next < end; ++next)
                {
                    var weights = cursor.Include(next, layout.Blocks[next]);
                    if (weights.Transfer > download) break;
                    peak = Math.Max(peak, workspace[next]);
                    var stage = Measure(start, next + 1, weights, peak);
                    if (stage.MemoryBytes > capacity || !Fits(stage, 1)) break;
                    if (allowed == null || Array.BinarySearch(allowed, next + 1) >= 0) last = stage;
                }
                if (last.Range.Count == 0) return int.MaxValue;
                if (result != null) result[used] = last;
                ++used;
                start = last.Range.End;
            }
            return used;
        }
    }
}
