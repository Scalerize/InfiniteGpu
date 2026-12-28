using System.Text.Json;
using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Features.Dispatch.Application;
using InfiniteGPU.Backend.Features.ExecutionPlans.Domain;
using InfiniteGPU.Backend.Features.Inference.Application;
using InfiniteGPU.Backend.Features.Inference.Domain;
using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Backend.Features.Pricing.Domain;
using InfiniteGPU.Backend.Features.Tasks.Commands;
using Job = InfiniteGPU.Backend.Data.Entities.Task;

namespace InfiniteGPU.Backend.Features.Dispatch.Infrastructure;

/// <summary>Escalate a direct ONNX inference to a bounded compiler only when a whole run cannot be placed.</summary>
internal static partial class OnnxCompilerAdmission
{
    // InferenceSpec puts this server-generated field first. Older compilers may
    // allocate the entire model, so they cannot claim this reduced reservation.
    internal const string SpecPrefix = "{\"compilation\":{";
    // Both the original inline compiler and the later disk-backed compiler
    // carry this server-authored mode, including jobs queued before V5.
    internal const string CompilerMarker = "\"runMode\":\"compile\"";
    internal sealed record Placement(long RamBytes, string Spec);

    internal static bool CanChooseBatches(CreateTaskCommand request) =>
        request is { Type: TaskType.Inference, FillBindingsViaApi: false, Partitioning: null,
            Inference.Outputs: { Count: > 0 } outputs } && PlanGraph.CanJoin(outputs);

    internal static Task<Placement?> SelectAsync(AppDbContext db, Job job, RunContext? context,
        FrozenPrice price, PartitioningOptionsDto? options, long inputs, int examples,
        DispatchOptions dispatch, InferenceOptions limits, CancellationToken ct, OnnxPackageDto? package = null,
        bool automaticBatches = false, KernelProfileDto? kernelProfile = null) =>
        SelectAsync(db, job, context?.Target ?? RunTarget.Network, (context?.Quote ?? price).ConservativeHourly,
            job.CreatedAt, options, inputs, examples, dispatch, limits, ct, package, automaticBatches, kernelProfile);

    private static async Task<Placement?> SelectAsync(AppDbContext db, Job job, RunTarget target,
        decimal hourly, DateTime now, PartitioningOptionsDto? options, long inputs, int examples,
        DispatchOptions dispatch, InferenceOptions limits, CancellationToken ct, OnnxPackageDto? package,
        bool automaticBatches, KernelProfileDto? kernelProfile)
    {
        if (job.Type != TaskType.Inference || package == null && options is { Enabled: false } ||
            job.OnnxModelBlobUri == null || examples < 1) return null;
        // A pre-upgrade deferred request can become a compiler after rollout.
        if (KernelProfileDto.ReservesAccelerator(job.RequiresGpu, job.RequiresNpu, job.RequiredVideoMemoryBytes))
            kernelProfile ??= KernelRuntimeDto.Current.Profile;
        if (options is { MicroBatchCount: < 1 } || options?.MicroBatchCount > limits.MaxMicroBatches)
            throw new AdmissionException(422, "Invalid ONNX microbatch count.");
        int maxStages = Math.Min(limits.MaxStages, limits.MaxStageRuns / examples / (options?.MicroBatchCount ?? 1));
        if (options is { TensorParallel: true } && !options.CanSplitTensor(maxStages, limits.MaxStageRuns))
            throw new AdmissionException(422, "This request leaves no room for all tensor branches and their reduction.");
        if (maxStages < 1 && package == null) return null;
        if (package != null)
        {
            if (options is { Enabled: false })
                throw new AdmissionException(422, "This pinned ONNX export requires distributed inference within the package limit.");

            // Only the graph and its input metadata are needed on the compiler. Executors
            // independently fetch their assigned weight ranges, even for a single stage.
            long graph = checked(2 * package.GraphBytes + 3 * inputs);
            long reserved = OnnxMemory.Committed(graph, false);
            long transfers = PinnedTransferLimit(package, limits);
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
            if (disk >= job.RequiredDiskBytes) compilerRam = Math.Max(compilerRam, ram);
            if (Capacity(job, pc, job.ResourceSafetyFactor, kernelProfile) == null) continue;
            if (job.RequiredComputeTops > 0 && !job.RequiresGpu && !job.RequiresNpu)
                ram = Math.Min(ram, AutomaticBudget(job.RequiredComputeTops, pc, job.ResourceSafetyFactor,
                    job.Type == TaskType.Inference, kernelProfile));
            canExecute = true;
            // Preserve direct execution and explicitly requested ordinary plans when
            // a complete reservation fits. Never assemble RAM and disk across PCs.
            if (job.RequiredRamBytes <= ram && job.RequiredDiskBytes <= disk &&
                job.RequiredVideoMemoryBytes <= pc.Video * job.ResourceSafetyFactor &&
                (!pc.UnifiedMemory || job.RequiredVideoMemoryBytes <= ram - job.RequiredRamBytes)) return null;
        }
        if (!canExecute || compilerRam <= 0) return null;
        compilerRam = Math.Min(job.RequiredRamBytes, compilerRam);
        long wire = OnnxMemory.CompilerWireLimit(compilerRam, inputs);
        if (wire == 0) return null;
        return Compile(compilerRam, Math.Min(wire, (long)limits.MaxModelMiB << 20), 0);

        Placement Compile(long ram, long maximum, long transfers)
        {
            if (maxStages < 1) throw new AdmissionException(422, "The ONNX batch exceeds the execution limit.");
            int batches = Math.Min(limits.MaxStageRuns, limits.MaxMicroBatches);
            bool choose = automaticBatches && options == null && examples == 1 && batches > 1;
            var spec = new InferenceSpec("compile", job.OnnxModelBlobUri, TaskType.Inference,
                options ?? new PartitioningOptionsDto { Enabled = true })
            {
                KernelProfile = kernelProfile,
                Compilation = new OnnxCompilationDto(maximum, maxStages, package, transfers)
                {
                    MaxAutoMicroBatches = choose ? batches : null,
                    MaxStageRuns = choose ? limits.MaxStageRuns : null
                }
            };
            return new(ram, JsonSerializer.Serialize(spec, InferenceRequest.Json));
        }
    }

    internal static long PinnedTransferLimit(OnnxPackageDto package, InferenceOptions limits)
    {
        long maximum = (long)limits.MaxExternalModelGiB << 30;
        if (package.WeightBytes <= 0 || package.GraphBytes is <= 0 or > OnnxPackageDto.MaxGraphBytes ||
            package.WeightBytes > maximum - package.GraphBytes)
            throw new AdmissionException(422, "The graph and its pinned weights exceed the ONNX package limit.");
        return Math.Min(maximum, checked(2 * package.WeightBytes + package.GraphBytes + (16L << 20)));
    }

    internal static StageCapacityDto? Capacity(Job task, WorkerOffers.Offer pc, decimal safety,
        KernelProfileDto? profile = null) =>
        Capacity(task.RequiredComputeTops, task.RequiredNetworkMbps, task.RequiresGpu, task.RequiresNpu, pc, safety,
            task.RequiredVideoMemoryBytes, task.Type == TaskType.Inference, profile);

    internal static StageCapacityDto? Capacity(double tops, double network, bool gpu, bool npu, WorkerOffers.Offer pc,
        decimal safety, long videoReservation = 0, bool inference = true, KernelProfileDto? profile = null)
    {
        if (network > (pc.Network ?? 0)) return null;
        if ((gpu || videoReservation > 0) && (npu || !pc.Gpu || pc.Provider != "gpu" || pc.Video <= 0 ||
            !gpu && videoReservation > pc.Video * safety)) return null;
        if (npu && !(pc.Npu && pc.Provider is "npu" or "gpu")) return null;
        long budget = (long)(pc.Ram * safety);
        if (tops > 0)
        {
            if (gpu || npu || videoReservation > 0)
            {
                var rate = Rates(pc, out _).For(npu ? "npu" : "gpu");
                if (tops > rate) return null;
            }
            else budget = AutomaticBudget(tops, pc, safety, inference, profile);
        }
        if (pc.UnifiedMemory && !gpu) budget -= videoReservation;
        long ram = OnnxMemory.GraphCapacity(budget, gpu || npu);
        if (gpu)
        {
            ram = Math.Min(ram, (long)(pc.Video * safety));
            if (pc.UnifiedMemory) ram = UnifiedGraphCapacity(budget, ram);
        }
        long disk = (long)(pc.Disk * safety);
        return ram > 0 && disk >= StageCapacityDto.RequiredDisk(0) ? new(ram, disk) : null;
    }

    private static ComputeRates Rates(WorkerOffers.Offer pc, out HardwareCapabilitiesDto? live)
    {
        live = LiveWorkers.CapabilitiesFor(pc.Id, pc.Owner, pc.ConnectionId);
        return ComputeRates.Remaining(live, pc.UsedTops, pc.Provider, pc.Tops ?? 0);
    }

    // Preliminary compiler window. Actual stage families are checked again at grant time.
    // An acceleration-only fit must carry its driver and, for GPU, a full second arena.
    private static long AutomaticBudget(double minimum, WorkerOffers.Offer pc, decimal safety, bool inference,
        KernelProfileDto? profile)
    {
        var rates = Rates(pc, out var hardware);
        if (rates.Cpu >= minimum) return (long)(pc.Ram * safety);
        if (!inference || profile?.CpuOnly == true || hardware is not
            { DeviceKind: ClientDeviceKind.Desktop, CpuEstimatedTops: > 0, AutomaticOnnx: true,
              Engines: { OnnxInference: true, AcceleratorsAllowed: true, OnnxTimings: { Valid: true } timings } } ||
            hardware.KernelRuntime != KernelRuntimeDto.Current)
            return 0;
        var free = pc.Ram - (long)decimal.Ceiling(OnnxMemory.AcceleratorOverhead / safety);
        if (free <= 0) return 0;
        if (pc.Npu && rates.Npu >= minimum && Usable(timings.Npu))
            return (long)(free * safety);
        if (pc.Gpu && pc.Provider == "gpu" && rates.Gpu >= minimum && Usable(timings.Gpu))
            return (long)(Math.Min(pc.Video, pc.UnifiedMemory ? free / 2 : free) * safety);
        return 0;

        static bool Usable(KernelTiming[] timings) => timings.Any(t => t.SmallRun > 0 || t.LargeRun > 0);
    }

    // At most one extra allocation of the stage peak for GPU storage. The host process
    // commitment is bucketed, so subtracting the peak after inverting it would over-reserve.
    private static long UnifiedGraphCapacity(long budget, long maximum)
    {
        long low = 0, high = maximum;
        while (low < high)
        {
            long mid = low + (high - low + 1) / 2;
            if (OnnxMemory.Committed(mid, true) <= budget - mid) low = mid;
            else high = mid - 1;
        }
        return low;
    }
}
