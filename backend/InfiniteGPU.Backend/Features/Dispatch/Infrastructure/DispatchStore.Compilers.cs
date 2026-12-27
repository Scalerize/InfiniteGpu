using System.Text.Json;
using InfiniteGPU.Backend.Data.Entities;
using InfiniteGPU.Backend.Features.Dispatch.Application;
using InfiniteGPU.Backend.Features.ExecutionPlans.Domain;

namespace InfiniteGPU.Backend.Features.Dispatch.Infrastructure;

public sealed partial class DispatchStore
{
    private sealed record Mode(string RunMode, OnnxCompilationDto? Compilation, CapturedSgdDto? CapturedSgd,
        PartitioningOptionsDto? Partitioning, KernelProfileDto? KernelProfile);

    private static bool IsCompiler(Subtask job) =>
        !job.Pipeline && !job.Cooperative && job.ExecutionStageId == null && job.OnnxModelBlobUri != null &&
        job.ExecutionSpecJson is { Length: > 0 } json && JsonSerializer.Deserialize<Mode>(json, Json)?.RunMode == "compile";

    private sealed record CompilerWindow(StageCapacityDto[] Capacities, bool CanRepeat);

    // Compilation in the stored spec selects a different path for disk-backed
    // models. A lease-only cap also applies to ordinary in-memory compilers.
    internal static int? CompilerTensorLimit(int? maxInputMiB, int protocol) =>
        protocol >= HardwareCapabilitiesDto.CaptureProtocol && maxInputMiB is int value &&
        value < StagePorts.MaximumMiB ? StagePorts.Bytes(value) : null;

    private async Task<Dictionary<Guid, CompilerWindow>?> CompilerCapacitiesAsync(
        IReadOnlyList<DispatchRow> rows, DateTime now, CancellationToken ct)
    {
        var compilers = rows.Where(r => IsCompiler(r.Work)).ToArray();
        if (compilers.Length == 0) return null;
        var ids = compilers.Select(r => r.Work.Id).ToArray();
        var since = now.AddMinutes(-_limits.MaxProfileAgeMinutes);
        var offers = new List<WorkerOffers.Offer>();
        var selection = new WorkerOffers.Request(WorkerOffers.Engine.Onnx, "", RunTarget.Network, null, "");
        var local = compilers.All(r => r.Parent.Personal)
            ? LiveWorkers.OwnedBy(compilers.Select(r => r.Parent.UserId).Distinct()) : null;
        await foreach (var offer in WorkerOffers.ReadAsync(db, since, ids, selection, ct, local))
            offers.Add(offer);
        return compilers.ToDictionary(r => r.Work.Id, r => EligibleCapacities(r, offers));
    }

    private CompilerWindow EligibleCapacities(DispatchRow row, List<WorkerOffers.Offer> offers)
    {
        var task = row.Parent;
        var safety = row.Work.ResourceSafetyFactor;
        var mode = JsonSerializer.Deserialize<Mode>(row.Work.ExecutionSpecJson, Json);
        var package = mode?.Compilation?.Package;
        int protocol = package?.Captured == true || mode?.CapturedSgd != null ||
            mode?.Partitioning?.TensorParallel == true || mode?.KernelProfile != null ||
            KernelProfileDto.ReservesAccelerator(task.RequiresGpu, task.RequiresNpu, task.RequiredVideoMemoryBytes)
            ? HardwareCapabilitiesDto.CaptureProtocol :
            package != null ? HardwareCapabilitiesDto.TensorProtocol : 2;
        var options = new List<StageCapacityDto>();
        var current = task.Type == TaskType.Inference && row.Work.ShardCount == 1 &&
            IterationProgram.Allowed(mode?.Partitioning) && PlanGraph.HasExplicitOutputs(row.Work.Params)
                ? new List<StageCapacityDto>() : null;
        foreach (var pc in offers)
        {
            if (pc.ProtocolVersion < protocol || task.Type == TaskType.Train && !pc.OnnxTraining ||
                !pc.Eligible(task.UserId, task.Personal, task.Mixed, task.ReferenceHourly)) continue;
            if (OnnxCompilerAdmission.Capacity(task, pc, safety) is not { } capacity) continue;
            if (mode?.CapturedSgd != null)
            {
                // Earlier stages only need their own ranges. One worker has to
                // accommodate both the terminal stage and the optimizer files.
                long remaining = (long)(pc.Ram * safety) - 3L * (mode.Compilation?.MaxGradientContributionBytes ?? 0);
                capacity = capacity with
                {
                    OptimizerMemoryBytes = remaining < row.Work.RequiredRamBytes ? 0 :
                        Math.Min(capacity.MemoryBytes, OnnxMemory.GraphCapacity(remaining, false)),
                    OptimizerDiskBytes = Math.Max(0, capacity.DiskBytes - row.Work.RequiredDiskBytes)
                };
            }
            options.Add(capacity);
            if (pc.ProtocolVersion >= HardwareCapabilitiesDto.CaptureProtocol) current?.Add(capacity);
        }
        var window = CapacityWindow(options, _limits.OfferLimit);
        // A legacy PC must not enlarge the memory/disk envelope granted to a
        // repeating program. The ordinary planner still sees every valid offer.
        return new(window, current != null && Covers(current, window));
    }

    internal static bool Covers(IReadOnlyCollection<StageCapacityDto> current, IReadOnlyList<StageCapacityDto> window) =>
        window.Count > 0 && window.All(required => current.Any(pc => pc.MemoryBytes >= required.MemoryBytes &&
            pc.DiskBytes >= required.DiskBytes));

    // Keep an actual optimizer candidate even when its RAM is lower than every
    // ordinary stage candidate in a truncated window. A PC with no scratch disk
    // cannot lend its RAM to one with no remaining memory.
    internal static StageCapacityDto[] CapacityWindow(IReadOnlyCollection<StageCapacityDto> offers, int limit)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        var window = offers.OrderByDescending(c => c.MemoryBytes).ThenByDescending(c => c.DiskBytes)
            .Take(limit).ToArray();
        if (window.Length == offers.Count) return window;
        var best = offers.Where(c => c.OptimizerMemoryBytes > 0 &&
                c.OptimizerDiskBytes >= StageCapacityDto.RequiredDisk(0))
            .MaxBy(c => Math.Min(c.OptimizerMemoryBytes!.Value, c.OptimizerDiskBytes!.Value));
        if (best != null && !window.Contains(best)) window[^1] = best;
        return window;
    }
}
