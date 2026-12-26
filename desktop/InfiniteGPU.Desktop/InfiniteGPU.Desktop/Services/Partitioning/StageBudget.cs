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
    internal int MaximumStages { get; }
    internal int Count => _devices.Length;

    internal StageBudget(long target, IReadOnlyList<StageCapacityDto>? available = null,
        OnnxCompilationDto? compilation = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(target);
        if (compilation is { MaxStageModelBytes: <= 0 } or { MaxStages: < 1 or > StagePlanner.MaxStages })
            throw new ArgumentOutOfRangeException(nameof(compilation));
        MaximumStages = compilation?.MaxStages ?? StagePlanner.MaxStages;
        if (available is { Count: > 0 })
        {
            _devices = available.OrderByDescending(c => c.MemoryBytes).ToArray();
            if (_devices.Any(d => d.MemoryBytes <= 0 || d.DiskBytes < 0))
                throw new ArgumentException("Invalid worker capacities.", nameof(available));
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
            long bytes = Math.Min(Array.MaxLength, Math.Min(Ceiling, both) / 2);
            WireCeiling = Math.Max(WireCeiling, bytes);
        }
        if (compilation != null) WireCeiling = Math.Min(WireCeiling, compilation.MaxStageModelBytes);
    }

    private static long AvailableMemory()
    {
        var info = GC.GetGCMemoryInfo();
        long free = info.TotalAvailableMemoryBytes - Math.Max(info.MemoryLoadBytes, GC.GetTotalMemory(false));
        if (free <= 0) throw new InsufficientMemoryException("Cannot determine a usable local memory budget.");
        return Math.Max(1L, (long)(free * 0.8m));
    }

    internal int Eligible(StageWindow window) => Eligible(window.Required, window.WireBytes, window.RemoteRuns);

    internal int Eligible(long peak, long modelBytes, long remoteRuns = 0)
    {
        if (peak > Ceiling || modelBytes > WireCeiling || remoteRuns > HubClient.GraphRanges.MaxRuns) return 0;
        long disk = StageCapacityDto.RequiredDisk(modelBytes);
        long memory = Math.Max(peak, modelBytes * 2);
        int count = 0;
        foreach (var device in _devices)
        {
            if (device.MemoryBytes < memory) break;
            if (device.DiskBytes >= disk) count++;
        }
        return count;
    }
}
