using System;
using System.Collections.Generic;
using System.Linq;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Desktop.Services.Partitioning;

/// <summary>Each capacity is one eligible PC. A stage must fit both resources on that same PC.</summary>
internal sealed class StageBudget
{
    private readonly StageCapacityDto[] _devices;
    internal long Ceiling { get; }
    internal long WireCeiling { get; }
    internal StageLimits Limits { get; }
    internal long MaximumTransferBytes { get; }
    internal int MaxAutoMicroBatches { get; } = 1;
    internal int MaxStageRuns { get; } = int.MaxValue;
    internal bool CompareWholeAndBranches { get; }
    internal bool AllowIterationReuse { get; init; }
    internal CapturedSgdDto? Gradients { get; init; }
    internal int? MaxGradientContributionBytes { get; }
    internal int MaximumStages { get; }
    internal int Count => _devices.Length;

    // Null is a legacy server without snapshots. An explicit empty list
    // means the current target has no eligible executor, including this PC.
    internal static void VerifyOffers(IReadOnlyCollection<StageCapacityDto>? available)
    {
        if (available is { Count: 0 })
            throw new InvalidOperationException("No eligible PC is available for the requested ONNX stages.");
        if (available?.Any(d => d == null || d.MemoryBytes <= 0 || d.DiskBytes < 0 ||
            d.OptimizerMemoryBytes.HasValue != d.OptimizerDiskBytes.HasValue ||
            d.OptimizerMemoryBytes < 0 || d.OptimizerMemoryBytes > d.MemoryBytes ||
            d.OptimizerDiskBytes < 0 || d.OptimizerDiskBytes > d.DiskBytes) == true)
            throw new ArgumentException("Invalid worker capacities.", nameof(available));
        if (available?.Any(d => d.OptimizerMemoryBytes.HasValue) == true &&
            (available.Any(d => !d.OptimizerMemoryBytes.HasValue) ||
             !available.Any(d => d.OptimizerMemoryBytes > 0 && d.OptimizerDiskBytes >= StageCapacityDto.RequiredDisk(0))))
            throw new InvalidOperationException("No eligible PC can run the training optimizer.");
    }

    internal StageBudget(long target, IReadOnlyList<StageCapacityDto>? available = null,
        OnnxCompilationDto? compilation = null, StageLimits? limits = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(target);
        if (compilation is { MaxStageModelBytes: <= 0 } or { MaxStages: < 1 or > StagePlanner.MaxStages })
            throw new ArgumentOutOfRangeException(nameof(compilation));
        MaximumStages = compilation?.MaxStages ?? StagePlanner.MaxStages;
        Limits = limits ?? StageLimits.Default;
        if (Limits.ContributionBytes <= 0) throw new ArgumentOutOfRangeException(nameof(limits));
        MaxGradientContributionBytes = compilation?.MaxGradientContributionBytes is { } gradientBytes
            ? Math.Min(gradientBytes, Limits.ContributionBytes) : null;
        MaximumTransferBytes = compilation?.Package == null ? long.MaxValue : compilation.MaxTransferBytes;
        if (compilation is { CanChooseBatches: true })
        {
            CompareWholeAndBranches = true;
            MaxStageRuns = compilation.MaxStageRuns!.Value;
            MaxAutoMicroBatches = Math.Min(compilation.MaxAutoMicroBatches!.Value, MaxStageRuns);
            MaximumStages = Math.Min(MaximumStages, MaxStageRuns);
        }
        VerifyOffers(available);
        if (available != null)
        {
            _devices = available.OrderByDescending(c => c.MemoryBytes).ToArray();
            Ceiling = target == 0 ? _devices[0].MemoryBytes : Math.Min(target, _devices[0].MemoryBytes);
        }
        else
        {
            // Local analysis and clients connected to a server predating capacity snapshots.
            Ceiling = target == 0 ? AvailableMemory() : target;
            _devices = [new(Ceiling, long.MaxValue)];
        }
        // Model serialization and temporary storage are both live during admission.
        // A PC with plenty of RAM and a different PC with enough disk cannot be combined.
        foreach (var device in _devices)
        {
            if (device.DiskBytes < StageCapacityDto.RequiredDisk(0)) continue;
            long both = Math.Min(device.MemoryBytes, device.DiskBytes);
            long bytes = Math.Min(Limits.ArtifactBytes, Math.Min(Ceiling, both) / 2);
            WireCeiling = Math.Max(WireCeiling, bytes);
        }
        if (compilation != null) WireCeiling = Math.Min(WireCeiling, compilation.MaxStageModelBytes);
    }

    private StageBudget(StageBudget source, int batches)
    {
        CompareWholeAndBranches = source.CompareWholeAndBranches;
        AllowIterationReuse = source.AllowIterationReuse;
        Gradients = source.Gradients;
        MaxGradientContributionBytes = source.MaxGradientContributionBytes;
        _devices = source._devices;
        Limits = source.Limits;
        Ceiling = source.Ceiling;
        WireCeiling = source.WireCeiling;
        MaximumStages = Math.Min(source.MaximumStages, source.MaxStageRuns / batches);
        MaximumTransferBytes = source.MaximumTransferBytes / batches;
    }

    internal StageBudget ForBatches(int count) => count is > 0 && count <= MaxAutoMicroBatches
        ? new StageBudget(this, count) : throw new ArgumentOutOfRangeException(nameof(count));

    private static long AvailableMemory()
    {
        var info = GC.GetGCMemoryInfo();
        return LocalAllowance(info.TotalAvailableMemoryBytes, GC.GetTotalMemory(false),
            info.HighMemoryLoadThresholdBytes, info.MemoryLoadBytes);
    }

    internal static long LocalAllowance(long heapLimit, long managedBytes, long pressureThreshold, long physicalLoad)
    {
        // With a GC heap limit, TotalAvailableMemoryBytes can be much smaller than the
        // physical RAM of the PC. Compare each usage with a ceiling in the same scope.
        long heapFree = heapLimit - managedBytes;
        long hostFree = Math.Max(heapLimit, pressureThreshold) - physicalLoad;
        long free = Math.Min(heapFree, hostFree);
        if (free <= 0) throw new InsufficientMemoryException("Cannot determine a usable local memory budget.");
        return Math.Max(1L, (long)(free * 0.8m));
    }

    internal int Eligible(StageWindow window) => !window.FitsTransfer() ? 0 :
        Eligible(window.Required, window.WireBytes, window.RemoteRuns, window.Terminal);

    // At one level a PC can own only one simultaneous branch. Visit the most
    // memory-constrained jobs first and leave larger disks for the remaining jobs.
    // Eligibility depends monotonically on both resources of the same PC.
    internal int Concurrent(IReadOnlyList<PartitionNode> level)
    {
        int assignments = 0;
        var occupied = new bool[_devices.Length];
        foreach (var stage in level.OrderByDescending(s => Math.Max(s.EstimatedMemoryBytes, s.SerializedBytes * 2)))
        {
            long ram = Math.Max(stage.EstimatedMemoryBytes, stage.SerializedBytes * 2);
            long disk = StageCapacityDto.RequiredDisk(stage.SerializedBytes);
            if (ram > Ceiling || stage.SerializedBytes > WireCeiling) continue;
            int best = -1;
            for (int i = 0; i < _devices.Length && _devices[i].MemoryBytes >= ram; i++)
                if (!occupied[i] && _devices[i].DiskBytes >= disk &&
                    (best < 0 || _devices[i].DiskBytes < _devices[best].DiskBytes)) best = i;
            if (best < 0) continue;
            occupied[best] = true;
            if (++assignments == _devices.Length) break;
        }
        return assignments;
    }

    internal int Eligible(long peak, long modelBytes, long remoteRuns = 0, bool terminal = false)
    {
        if (peak > Ceiling || modelBytes > WireCeiling || remoteRuns > HubClient.GraphRanges.MaxRuns) return 0;
        long disk = StageCapacityDto.RequiredDisk(modelBytes);
        long memory = Math.Max(peak, modelBytes * 2);
        int count = 0;
        foreach (var device in _devices)
        {
            if (device.MemoryBytes < memory) break;
            if (terminal && (device.OptimizerMemoryBytes < memory || device.OptimizerDiskBytes < disk)) continue;
            if (device.DiskBytes >= disk) count++;
        }
        return count;
    }
}
