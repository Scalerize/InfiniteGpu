namespace InfiniteGPU.Compute.Planning;

public sealed partial class DevicePlanner
{
    // An activation too large for the transport keeps both adjacent operations on the same
    // worker. The final block is not a cut; a separate decoder checks its own input contract.
    private DevicePlanner Boundaries(long maximum, ref Func<int, long?>? transferBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maximum);
        var blocks = layout.Blocks;
        int first = 0, last = blocks.Length - 1;
        if (last < 1) return this;

        // A checkpoint may describe pure preprocessing or pooling without any parameters.
        // Keep those operations with the closest weights. A stage must be materializable
        // even when the caller requests one worker per logical block.
        if (layout.Shared.Transfer == 0)
        {
            while (first < last && blocks[first] == default) first++;
            while (last > first && blocks[last] == default) last--;
        }
        if (first == 0 && last == blocks.Length - 1 && (maximum == long.MaxValue || transferBytes == null))
            return this;
        var bytes = new long?[blocks.Length - 1];
        int forbidden = 0;
        for (int i = 0; i < bytes.Length; i++)
        {
            long? size = transferBytes?.Invoke(i);
            if (size < 0) throw new ArgumentOutOfRangeException(nameof(transferBytes));
            if (i < first || i >= last || size > maximum) forbidden++;
            else bytes[i] = size ?? 0;
        }
        if (transferBytes != null) transferBytes = index => bytes[index];
        if (forbidden == 0) return this;
        var cuts = layout.Schedule(bytes, default).CanCut;
        int next = 0;
        var allowed = new int[layout.Blocks.Length - forbidden];
        for (int i = 0; i < bytes.Length; ++i)
            if (cuts[i + 1]) allowed[next++] = i + 1;
        allowed[next] = layout.Blocks.Length;
        return new DevicePlanner(layout with { AllowedEnds = allowed }, runtime, workspace, devices, scratchDisk, inputDisk);
    }

    // Work on indivisible ranges only after tile size and weight streaming have been applied.
    // Peak temporary space is shared within a range. Disk and resident weights remain additive.
    private DeviceStage[] PlaceIntervals(int[] allowed, int requested, int maxStages, int windows)
    {
        int n = layout.Blocks.Length;
        if (n == 0 || n != workspace.Length || requested < 0 || requested > n || requested > maxStages)
            throw new ArgumentException("Invalid placement parameters.");

        // Autoregressive feedback may already have collapsed the suffix into one final block.
        int last = Array.BinarySearch(allowed, n);
        if (last < 0) last = ~last;
        var costs = new BlockFootprint[last + 1];
        var scratch = new long[costs.Length];
        int block = 0, tied = 0;
        for (int part = 0; part < costs.Length; part++)
        {
            int end = Math.Min(allowed[part], n);
            for (; block < end; block++)
            {
                var cost = layout.Blocks[block];
                if (cost.Resident < 0 || cost.Transfer < 0 || workspace[block] < 0)
                    throw new ArgumentException("Negative pipeline resource requirement.");
                costs[part] += cost;
                scratch[part] = Math.Max(scratch[part], workspace[block]);
                if (block == layout.Network.TiedStart) tied = part;
            }
        }
        var compact = layout with { Blocks = costs, AllowedEnds = null, CompactTiedStart = tied };
        var planner = new DevicePlanner(compact, runtime, scratch, devices, scratchDisk, inputDisk);
        DeviceStage[] stages;
        try { stages = planner.PlanBlocks(Math.Min(requested, costs.Length), maxStages, windows); }
        catch (StageCapacityException error)
        {
            var stage = Restore(error.Stage);
            throw new StageCapacityException(stage.Range.Start, stage, error.MaximumMemory)
                { RequiredDisk = error.RequiredDisk, MaximumDisk = error.MaximumDisk };
        }
        for (int i = 0; i < stages.Length; i++)
            stages[i] = stages[i] with { Stage = Restore(stages[i].Stage) };
        return stages;

        BlockStage Restore(BlockStage stage)
        {
            int start = stage.Range.Start == 0 ? 0 : allowed[stage.Range.Start - 1];
            int end = Math.Min(allowed[stage.Range.End - 1], n);
            return stage with { Range = new(start, end - start) };
        }
    }
}
