namespace InfiniteGPU.Compute.Planning;

/// <summary>Partitions a chain against usable memory and disk measured on the same PCs. Stages run
/// sequentially, so a PC can be reused. Parallel windows require independent offers for the same range.</summary>
public sealed partial class DevicePlanner(PipelineLayout layout, long runtime, long[] workspace,
    PipelineDevice[] devices, long scratchDisk, long inputDisk)
{
    private readonly long _memory = checked(runtime + layout.MetadataBytes + layout.Shared.Resident);
    private readonly long _download = checked(layout.MetadataBytes + layout.Shared.Transfer);

    /// <summary>Maximum transient space at a specific operation. Only consider PCs with enough
    /// disk for that operation. This can lower the tile size without shortening the input.</summary>
    public long ScratchCapacity(int block, long target)
    {
        if ((uint)block >= (uint)layout.Blocks.Length || target < 0)
            throw new ArgumentOutOfRangeException(nameof(block));
        var cost = layout.Blocks[block];
        var duplicate = layout.Duplicate(block, block + 1);
        long required = checked(_memory + cost.Resident - duplicate.Resident);
        long disk = checked(_download + cost.Transfer - duplicate.Transfer + scratchDisk + (block == 0 ? inputDisk : 0));
        long available = devices.Length == 0 ? long.MaxValue : devices.Where(d => d.DiskBytes >= disk)
            .Select(d => d.MemoryBytes).DefaultIfEmpty().Max();
        if (target > 0) available = Math.Min(available, target);
        return Math.Max(0, available - required);
    }

    // Cap the offers before any search so disk-aware rebalancing, parallel windows, smaller
    // tiles and streamed weights all see exactly the same budget. With no connected PC the
    // user ceiling still applies, but there is no device preference to persist.
    private DevicePlanner Limit(long target)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(target);
        if (target == 0 || devices.Length > 0 && devices.All(d => d.MemoryBytes <= target)) return this;
        PipelineDevice[] constrained = devices.Length == 0
            ? [new(Guid.Empty, target, long.MaxValue, 0, 0, 0, false)]
            : devices.Select(d => d with { MemoryBytes = Math.Min(target, d.MemoryBytes) }).ToArray();
        return new DevicePlanner(layout, runtime, workspace, constrained, scratchDisk, inputDisk);
    }

    public DeviceStage[] Plan(long target, int requested, int maxStages, int windows, GenerationBudget? generation = null)
    {
        Func<int, long?>? transferBytes = null;
        return Limit(target).Boundaries(long.MaxValue, ref transferBytes)
            .PlanBlocks(requested, maxStages, windows, generation);
    }

    private DeviceStage[] PlanBlocks(int requested, int maxStages, int windows, GenerationBudget? generation = null)
    {
        if (generation is { } budget && RequiresTail(budget))
            return PlanFeedback(layout.Feedback!, budget, requested, maxStages, windows);
        if (windows < 1 || inputDisk < 0 || scratchDisk < 0 ||
            devices.Any(d => d.MemoryBytes < 0 || d.DiskBytes < 0))
            throw new ArgumentException("Invalid worker capacities.");
        if (layout.AllowedEnds is { } ends)
            return PlaceIntervals(ends, requested, maxStages, windows);

        // With no online devices, advertise the actual smallest executable peak. A queued task need
        // not wait for a fictitious fixed-size machine, and no preference survives a lost connection.
        long ceiling = devices.Length == 0 ? 1 : Math.Max(1, devices.Max(d => d.MemoryBytes));
        var plan = PipelinePlanner.PlaceBlocks(layout, runtime, ceiling, requested, maxStages, workspace, windows > 1);
        if (devices.Length == 0) return plan.Select(p => new DeviceStage(p, null, p.MemoryBytes)).ToArray();

        int fanOut = Math.Min(windows, devices.Length);
        if (plan.Any(p => !Fits(p, 1)))
        {
            // A user preference must not force a stage larger than every available PC. Check disk and
            // memory together and grow the number of stages when splitting can make the request fit.
            int minimum = Pack(long.MaxValue, 0, layout.Blocks.Length, 1, null);
            if (minimum > maxStages)
                throw new StageLimitException();
            int count = Math.Max(plan.Length, minimum);
            plan = Balance(0, layout.Blocks.Length, count, 1);
        }

        int tail = layout.SerialTail, end = layout.Blocks.Length - tail;
        int parallel = plan.Length - 1 - tail;
        if (parallel > 0 && fanOut > 1 && Fits(Measure(0, 1), 1) && (tail == 0 || Fits(Measure(end, end + 1), 1)))
        {
            // Feasibility is monotone in the number of copies. Retain this inexpensive solution
            // when the more precise per-window optimization has no room for improvement.
            int low = 1, high = fanOut;
            while (low < high)
            {
                int copies = low + (high - low + 1) / 2;
                if (Pack(ceiling, 1, end, copies, null) <= parallel) low = copies;
                else high = copies - 1;
            }
            if (low > 1 && !plan[1..^tail].All(s => Fits(s, low)))
            {
                var middle = Balance(1, end, parallel, low);
                if (middle.All(p => p.DownloadBytes > layout.MetadataBytes))
                {
                    plan[0] = Measure(0, 1);
                    middle.CopyTo(plan, 1);
                    if (tail > 0) plan[^1] = Measure(end, end + 1);
                }
            }
        }

        if (plan.Length >= 2 && devices.Length >= 2 && (windows == 1 || parallel == 0)) WidenChoice(plan);
        return Assign(plan, windows);
    }

    private long Disk(BlockStage stage) =>
        checked(stage.DownloadBytes + scratchDisk + (stage.Range.Start == 0 ? inputDisk : 0));

    private bool Fits(BlockStage stage, int copies)
    {
        long disk = Disk(stage);
        foreach (var device in devices)
            if (device.Fits(stage.MemoryBytes, disk) && --copies == 0) return true;
        return false;
    }

    /// <summary>Retain an existing stream policy while isolating a smaller contiguous
    /// operation. Both the original reservation and the resident subset are upper bounds.</summary>
    public DeviceStage Restrict(DeviceStage original, int start, int end)
    {
        var parent = original.Stage;
        if (parent.Range.Section != null || start < parent.Range.Start || start >= end || end > parent.Range.End)
            throw new InvalidDataException("A stage may only be cut inside its own complete blocks.");
        if (start == parent.Range.Start && end == parent.Range.End) return original;
        var local = Measure(start, end);
        return original with
        {
            Stage = local with { MemoryBytes = Math.Min(parent.MemoryBytes, local.MemoryBytes) }
        };
    }

    private BlockStage Measure(int start, int end)
    {
        BlockFootprint weights = default;
        long peak = 0;
        for (int i = start; i < end; i++)
        {
            weights += layout.Blocks[i];
            peak = Math.Max(peak, workspace[i]);
        }
        return Measure(start, end, weights, peak);
    }

    private BlockStage Measure(int start, int end, BlockFootprint weights, long peak)
    {
        var duplicate = layout.Duplicate(start, end);
        return new(new(start, end - start), checked(_memory + weights.Resident - duplicate.Resident + peak),
            checked(_download + weights.Transfer - duplicate.Transfer));
    }

    private BlockStage[] Balance(int start, int end, int count, int copies)
    {
        long low = _memory, high = devices.Max(o => o.MemoryBytes);
        while (low < high)
        {
            long mid = low + (high - low) / 2;
            if (Pack(mid, start, end, copies, null) <= count) high = mid;
            else low = mid + 1;
        }
        var result = new BlockStage[count];
        if (Pack(high, start, end, copies, result) != count)
            throw new InvalidOperationException("Could not place all layers.");
        return result;
    }

    // Removing a block cannot increase resident bytes, peak scratch or disk. Consequently the longest
    // feasible prefix minimizes the number of ranges under a given peak. Materialization leaves one
    // block per remaining stage when an explicit count exceeds that minimum.
    private int Pack(long peakLimit, int start, int end, int copies, BlockStage[]? result)
    {
        int count = 0;
        while (start < end)
        {
            int stop = result == null ? end : end - (result.Length - count - 1);
            int next = start;
            BlockFootprint weight = default;
            long scratch = 0;
            BlockStage accepted = default;
            while (next < stop)
            {
                weight += layout.Blocks[next];
                scratch = Math.Max(scratch, workspace[next]);
                var stage = Measure(start, next + 1, weight, scratch);
                if (stage.MemoryBytes > peakLimit || !Fits(stage, copies)) break;
                accepted = stage;
                next++;
            }
            if (next == start)
            {
                if (copies == 1 && peakLimit == long.MaxValue)
                {
                    var minimum = Measure(start, start + 1);
                    throw new StageCapacityException(start, minimum, devices.Max(d => d.MemoryBytes))
                    {
                        RequiredDisk = Disk(minimum), MaximumDisk = devices.Max(d => d.DiskBytes)
                    };
                }
                return int.MaxValue;
            }
            if (result != null)
            {
                if (count >= result.Length) return int.MaxValue;
                result[count] = accepted;
            }
            count++;
            start = next;
        }
        return count;
    }

    // A perfectly even cut may fit only the larger PC twice. Move it as little as possible so both
    // devices can participate. Linear work over the adjacent pair, including nonuniform scratch peaks.
    private void WidenChoice(BlockStage[] plan)
    {
        for (int i = 1; i < plan.Length; ++i)
        {
            var left = plan[i - 1];
            var right = plan[i];
            if (Distinct(left, right)) continue;

            int from = left.Range.Start, to = right.Range.End;
            var suffix = new long[to - from];
            BlockFootprint rest = default, prefix = default;
            for (int j = to - 1; j >= from; j--)
            {
                rest += layout.Blocks[j];
                suffix[j - from] = Math.Max(workspace[j], j == to - 1 ? 0 : suffix[j + 1 - from]);
            }
            long peak = 0, best = long.MaxValue;
            for (int cut = from + 1; cut < to; cut++)
            {
                var block = layout.Blocks[cut - 1];
                prefix += block;
                rest = new(rest.Resident - block.Resident, rest.Transfer - block.Transfer);
                peak = Math.Max(peak, workspace[cut - 1]);
                var first = Measure(from, cut, prefix, peak);
                var second = Measure(cut, to, rest, suffix[cut - from]);
                long cost = Math.Max(first.MemoryBytes, second.MemoryBytes);
                if (cost >= best || first.DownloadBytes <= layout.MetadataBytes || second.DownloadBytes <= layout.MetadataBytes ||
                    !Distinct(first, second)) continue;
                best = cost;
                plan[i - 1] = first;
                plan[i] = second;
            }
        }
    }

    private bool Distinct(BlockStage first, BlockStage second)
    {
        long a = Disk(first), b = Disk(second);
        bool left = false, right = false;
        foreach (var device in devices)
        {
            bool x = device.Fits(first.MemoryBytes, a), y = device.Fits(second.MemoryBytes, b);
            if (x && right || y && left) return true;
            left |= x;
            right |= y;
        }
        return false;
    }

    private DeviceStage[] Assign(BlockStage[] plan, int windows)
    {
        var used = new Dictionary<Guid, int>();
        var decisions = new DeviceStage[plan.Length];
        // Pick the scarcest ranges first. Dispatch treats these as hints and always rechecks eligibility.
        var candidates = plan.Select(s => devices.Where(d => d.Fits(s.MemoryBytes, Disk(s)))
            .OrderBy(d => d.ServiceTime(s)).ThenBy(d => d.Id).ToArray()).ToArray();
        foreach (int i in Enumerable.Range(0, plan.Length).OrderBy(i => candidates[i].Length)
                     .ThenByDescending(i => plan[i].MemoryBytes))
        {
            var eligible = candidates[i];
            var selected = eligible.MinBy(x => used.GetValueOrDefault(x.Id));
            used[selected.Id] = used.GetValueOrDefault(selected.Id) + 1;
            long capacity = selected.MemoryBytes;
            if (windows > 1 && i > 0 && i < plan.Length - layout.SerialTail)
                capacity = Math.Min(capacity, eligible.OrderByDescending(d => d.MemoryBytes)
                    .ElementAt(Math.Min(eligible.Length, windows) - 1).MemoryBytes);
            decisions[i] = new(plan[i], selected.Id == Guid.Empty ? null : selected.Id, capacity);
        }
        return decisions;
    }
}

public sealed class StageCapacityException(int block, BlockStage stage, long maximum)
    : InvalidOperationException("An individual model block exceeds the capacity of the connected workers.")
{
    public int Block { get; } = block;
    public BlockStage Stage { get; } = stage;
    public long MaximumMemory { get; } = maximum;
    public long RequiredDisk { get; init; }
    public long MaximumDisk { get; init; }
}
