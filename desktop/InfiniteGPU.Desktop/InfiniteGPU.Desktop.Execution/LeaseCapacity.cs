using System;
using System.IO;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Desktop.Services;

/// <summary>Reduce a grant against live capacity. Never expand a reservation or change its price.</summary>
internal readonly record struct LeaseCapacity(AutomaticOnnxDto? Automatic, long ProjectionBytes)
{
    internal static LeaseCapacity Check(SubtaskDto task, long availableRam, long availableDisk,
        long availableVideo, bool unified, bool npu)
    {
        var resources = task.ResourceRequirements;
        if (resources is not { RamBytes: > 0, DiskBytes: >= 0, VideoMemoryBytes: >= 0,
            SafetyFactor: >= .5m and <= .8m } || resources.RequiresNpu &&
            (resources.RequiresGpu || resources.VideoMemoryBytes > 0))
            throw new InvalidDataException("Invalid lease resources.");

        decimal safety = resources.SafetyFactor;
        decimal ram = decimal.Floor(availableRam * safety) - resources.RamBytes -
            (unified ? resources.VideoMemoryBytes : 0);
        decimal video = decimal.Floor(availableVideo * safety) - resources.VideoMemoryBytes;
        if (ram < 0 || resources.DiskBytes > availableDisk * safety || video < 0 ||
            resources.RequiresGpu && availableVideo <= 0 || resources.RequiresNpu && !npu)
            throw new InvalidOperationException("The assigned resources are no longer available.");

        // Compilation and the gradient engine have no permission for automatic inference.
        if (task.ExecutionSpec?.RunMode == "compile" || resources.ReservesAccelerator()) return default;
        if (task.ExecutionSpec?.RunMode is "language-stage" or "pipeline")
            return new(null, (long)(unified ? Math.Min(ram, video) : video));
        if (task.TaskType == TaskType.Train || task.ExecutionSpec?.KernelProfile?.CpuOnly == true ||
            task.ExecutionState?.AutomaticOnnx is not { } allowed || ram < OnnxMemory.AcceleratorOverhead)
            return default;

        // Mirror the optional allowance in AutomaticOnnx.Allocate. If the driver or arena no longer
        // fits, the base CPU reservation remains usable without an accelerator.
        bool gpu = allowed.Gpu && resources.RamBytes <= video &&
            (!unified || resources.RamBytes <= ram - OnnxMemory.AcceleratorOverhead);
        npu &= allowed.Npu;
        return gpu || npu ? new(new(gpu, npu), 0) : default;
    }
}
