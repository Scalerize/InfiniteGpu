using System.Text.Json;
using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Features.Inference.Application;
using InfiniteGPU.Backend.Features.Inference.Domain;
using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Backend.Features.Pricing.Domain;
using Job = InfiniteGPU.Backend.Data.Entities.Task;

namespace InfiniteGPU.Backend.Features.Dispatch.Infrastructure;

/// <summary>Escalate a direct ONNX inference to a bounded compiler only when a whole run cannot be placed.</summary>
internal static partial class OnnxCompilerAdmission
{
    // InferenceSpec puts this server-generated field first. Older compilers may
    // allocate the entire model, so they cannot claim this reduced reservation.
    internal const string SpecPrefix = "{\"compilation\":{";
    internal sealed record Placement(long RamBytes, string Spec);

    internal static Task<Placement?> SelectAsync(AppDbContext db, Job job, RunContext? context,
        FrozenPrice price, PartitioningOptionsDto? options, long inputs, int examples,
        DispatchOptions dispatch, InferenceOptions limits, CancellationToken ct, OnnxPackageDto? package = null) =>
        SelectAsync(db, job, context?.Target ?? RunTarget.Network, (context?.Quote ?? price).ConservativeHourly,
            job.CreatedAt, options, inputs, examples, dispatch, limits, ct, package);

    private static async Task<Placement?> SelectAsync(AppDbContext db, Job job, RunTarget target,
        decimal hourly, DateTime now, PartitioningOptionsDto? options, long inputs, int examples,
        DispatchOptions dispatch, InferenceOptions limits, CancellationToken ct, OnnxPackageDto? package)
    {
        if (job.Type != TaskType.Inference || package == null && options is { Enabled: false } ||
            job.OnnxModelBlobUri == null || examples < 1) return null;
        if (options is { MicroBatchCount: < 1 } || options?.MicroBatchCount > limits.MaxMicroBatches)
            throw new AdmissionException(422, "Invalid ONNX microbatch count.");
        int maxStages = Math.Min(limits.MaxStages, limits.MaxStageRuns / examples / (options?.MicroBatchCount ?? 1));
        if (maxStages < 1 && package == null) return null;
        if (package != null)
        {
            long maximum = (long)limits.MaxExternalModelGiB << 30;
            if (package.WeightBytes <= 0 || package.GraphBytes is <= 0 or > OnnxPackageDto.MaxGraphBytes ||
                package.WeightBytes > maximum - package.GraphBytes ||
                options is { Enabled: false })
                throw new AdmissionException(422, "This pinned ONNX export requires distributed inference within the package limit.");

            // Only the graph and its input metadata are needed on the compiler. Executors
            // independently fetch their assigned weight ranges, even for a single stage.
            long graph = checked(2 * package.GraphBytes + 3 * inputs);
            long reserved = OnnxMemory.Committed(graph, false);
            long transfers = Math.Min(maximum, checked(2 * package.WeightBytes + package.GraphBytes + (16L << 20)));
            return Compile(reserved, (long)limits.MaxModelMiB << 20, transfers);
        }
        var request = new WorkerOffers.Request(WorkerOffers.Engine.Onnx, job.UserId, target, hourly, "");
        var since = now.AddMinutes(-dispatch.MaxProfileAgeMinutes);
        bool canExecute = false;
        long compilerRam = 0;
        await foreach (var pc in WorkerOffers.ReadAsync(db, since, [], request, ct))
        {
            if (!pc.Eligible(job.UserId, target == RunTarget.Personal, target == RunTarget.Mixed, hourly) ||
                job.RequiredNetworkMbps > (pc.Network ?? 0)) continue;
            long ram = (long)(pc.Ram * job.ResourceSafetyFactor);
            long disk = (long)(pc.Disk * job.ResourceSafetyFactor);
            if (pc.ProtocolVersion >= HardwareCapabilitiesDto.TensorProtocol && disk >= job.RequiredDiskBytes)
                compilerRam = Math.Max(compilerRam, ram);
            if (Capacity(job, pc, job.ResourceSafetyFactor) == null) continue;
            canExecute = true;
            // Preserve direct execution and explicitly requested ordinary plans when
            // a complete reservation fits. Never assemble RAM and disk across PCs.
            if (job.RequiredRamBytes <= ram && job.RequiredDiskBytes <= disk &&
                job.RequiredVideoMemoryBytes <= pc.Video * job.ResourceSafetyFactor) return null;
        }
        if (!canExecute || compilerRam <= 0) return null;
        compilerRam = Math.Min(job.RequiredRamBytes, compilerRam);
        long wire = OnnxMemory.CompilerWireLimit(compilerRam, inputs);
        if (wire == 0) return null;
        return Compile(compilerRam, Math.Min(wire, (long)limits.MaxModelMiB << 20), 0);

        Placement Compile(long ram, long maximum, long transfers)
        {
            if (maxStages < 1) throw new AdmissionException(422, "The ONNX batch exceeds the execution limit.");
            var spec = new InferenceSpec("compile", job.OnnxModelBlobUri, TaskType.Inference,
                options ?? new PartitioningOptionsDto { Enabled = true })
            {
                Compilation = new OnnxCompilationDto(maximum, maxStages, package, transfers)
            };
            return new(ram, JsonSerializer.Serialize(spec, InferenceRequest.Json));
        }
    }

    internal static StageCapacityDto? Capacity(Job task, WorkerOffers.Offer pc, decimal safety)
    {
        if (task.RequiredComputeTops > (pc.Tops ?? 0) || task.RequiredNetworkMbps > (pc.Network ?? 0)) return null;
        if (task.RequiresGpu && !(pc.Gpu && pc.Provider == "gpu" && pc.Video > 0)) return null;
        if (task.RequiresNpu && !(pc.Npu && (pc.Provider == "npu" || pc.Provider == "gpu" && task.RequiredComputeTops <= 0)))
            return null;
        long ram = OnnxMemory.GraphCapacity((long)(pc.Ram * safety), task.RequiresGpu || task.RequiresNpu);
        if (task.RequiresGpu) ram = Math.Min(ram, (long)(pc.Video * safety));
        long disk = (long)(pc.Disk * safety);
        return ram > 0 && disk >= StageCapacityDto.RequiredDisk(0) ? new(ram, disk) : null;
    }
}
