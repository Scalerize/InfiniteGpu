using InfiniteGPU.Backend.Features.Dispatch.Application;
using InfiniteGPU.Backend.Features.Dispatch.Domain;

namespace InfiniteGPU.Backend.Features.Dispatch.Infrastructure;

/// <summary>Optional accelerators belong to one lease, never to the model or the price.</summary>
internal static class AutomaticOnnx
{
    // The server replaces the entire state on each grant. Heartbeats update only the
    // phase, message and nested metadata. Never search inside worker-supplied metadata.
    private const string Status = "\"phase\":\"assigned\",\"message\":\"Reserved by a worker\"}";
    internal const string Prefix = "{\"automaticOnnx\":{\"gpu\":";
    internal const string GpuPrefix = Prefix + "true,";
    internal const string BothPrefix = GpuPrefix + "\"npu\":true}";
    internal const string NpuPrefix = Prefix + "false,\"npu\":true}";
    internal const string PinnedGpuPrefix = GpuPrefix + "\"npu\":false},\"pinned\":true,";
    internal const string PinnedNpuPrefix = NpuPrefix + ",\"pinned\":true,";
    internal const string PinnedGpu = PinnedGpuPrefix + Status;
    internal const string PinnedNpu = PinnedNpuPrefix + Status;
    internal const string Both = BothPrefix + "," + Status;
    internal const string Gpu = GpuPrefix + "\"npu\":false}," + Status;
    internal const string Npu = NpuPrefix + "," + Status;
    internal const string Cpu = "{" + Status;

    internal static (Guid[] Gpu, Guid[] Npu, Guid[] Both) Allocate(IReadOnlyCollection<Candidate> selected)
    {
        List<Guid> gpu = [], npu = [], both = [];
        foreach (var group in selected.GroupBy(p => p.DeviceId))
        {
            var first = group.First();
            if (!group.Any(p => p.AutomaticOnnx) ||
                LiveWorkers.CapabilitiesFor(first.DeviceId, first.ProviderId, first.ConnectionId) is not { } hardware)
                continue;

            // All mandatory allocations in this batch take priority over optional ones.
            decimal video = first.AvailableVideo - group.Sum(p => decimal.Ceiling(p.Video / p.Safety));
            decimal ram = first.AvailableRam - group.Sum(p => p.HostReservation);
            double reserved = group.Sum(p => p.RequiredTops);
            foreach (var job in group.Where(p => p.AutomaticOnnx))
            {
                var (useGpu, useNpu, budget, driver) = Available(job, hardware, ram, video, reserved);
                if (useGpu || useNpu) ram -= driver;
                if (useGpu)
                {
                    video -= budget;
                    if (job.UnifiedMemory) ram -= budget;
                }
                if (useGpu && useNpu) both.Add(job.Id);
                else if (useGpu) gpu.Add(job.Id);
                else if (useNpu) npu.Add(job.Id);
            }
        }
        return (gpu.ToArray(), npu.ToArray(), both.ToArray());
    }

    // Share this calculation with ranking. Only Allocate actually grants permissions,
    // after accounting for every mandatory allocation in the selected batch.
    internal static (bool Gpu, bool Npu, decimal Budget, decimal Driver) Available(
        Candidate job, HardwareCapabilitiesDto hardware, decimal ram, decimal video, double batchTops = 0)
    {
        if (!job.AutomaticOnnx) return default;
        var targets = WorkerAccelerators.For(hardware) with { Optional = true };
        return Available(hardware, targets, ram, video, job.Ram, job.Safety, job.UnifiedMemory, job.UsedTops,
            job.RequiredTops > 0 ? Math.Max(batchTops, job.RequiredTops) : 0);
    }

    // Both reserved and optional accelerators must fit after the host reservation.
    // Only an optional grant needs an additional driver allowance.
    internal static (bool Gpu, bool Npu, decimal Budget, decimal Driver) Available(
        HardwareCapabilitiesDto hardware, WorkerAccelerators targets, decimal ram, decimal video, long workloadRam,
        decimal safety, bool unifiedMemory, double usedTops, double minimum)
    {
        if (hardware.Engines is not { } engines || !targets.Gpu && !targets.Npu) return default;
        if (targets.Optional && (!hardware.AutomaticOnnx || hardware.CpuEstimatedTops is not > 0 ||
            hardware.KernelRuntime != KernelRuntimeDto.Current && !engines.PortableRegions))
            return default;
        // The portable worker validates the complete tensor arena before dispatch.
        // The larger host reservation also includes the CLR and the graph reader.
        var arena = engines.PortableRegions ? WorkerEngineProfileDto.PortableTensorBytes : workloadRam;
        decimal budget = decimal.Ceiling(arena / safety);
        decimal driver = targets.Optional ? decimal.Ceiling(OnnxMemory.AcceleratorOverhead / safety) : 0;
        if (driver > ram) return default;
        bool gpu = targets.Gpu && hardware.ExecutionProvider == "gpu" && hardware.GpuEstimatedTops > 0 &&
            budget <= video && (!unifiedMemory || budget <= ram - driver);
        bool npu = targets.Npu && hardware.NpuEstimatedTops > 0 &&
            !string.IsNullOrWhiteSpace(hardware.NpuName);
        if (minimum > 0)
        {
            gpu &= hardware.GpuEstimatedTops - usedTops >= minimum;
            npu &= hardware.NpuEstimatedTops - usedTops >= minimum;
        }
        return (gpu, npu, budget, driver);
    }
}
