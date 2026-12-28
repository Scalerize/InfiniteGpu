using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Features.Delegation.Domain;
using InfiniteGPU.Backend.Features.Dispatch;
using InfiniteGPU.Backend.Features.Dispatch.Application;
using InfiniteGPU.Backend.Features.Dispatch.Infrastructure;
using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Backend.Features.Pricing.Domain;
using InfiniteGPU.Runtime;
using Job = InfiniteGPU.Backend.Data.Entities.Task;

namespace InfiniteGPU.Backend.Features.Delegation.Infrastructure;

/// <summary>Choose a whole physical ONNX region. The lease transaction rechecks the chosen worker.</summary>
internal sealed record RegionPlacement(Guid? Device, bool Gpu, bool Npu, FrozenPrice Price, KernelProfileDto Profile,
    string? PortableProfile = null)
{
    internal static async Task<RegionPlacement> SelectAsync(AppDbContext db, RunContext run, Job job,
        TaskResourceRequirementsDto resources, RateCard rates, long ram, long transferBytes, RegionWorkload work,
        DispatchOptions dispatch, CancellationToken ct)
    {
        var election = new Election(run, job.UserId, job.RequiredRamBytes, job.RequiredDiskBytes,
            job.RequiredNetworkMbps, job.RequiredComputeTops, job.ResourceSafetyFactor,
            new RegionDemand(resources.KernelProfile, ram, resources.SourceBytes, resources.InputBytes,
                transferBytes, work), rates, decimal.MaxValue, dispatch.PhoneSharingEnabled);
        var request = new WorkerOffers.Request(WorkerOffers.Engine.Region, job.UserId, run.Target, null, "");
        var since = job.CreatedAt.AddMinutes(-dispatch.MaxProfileAgeMinutes);
        await foreach (var pc in WorkerOffers.ReadAsync(db, since, [], request, ct)) election.Consider(pc);
        return election.Best ?? throw new AdmissionException(409, "No connected worker can run this region within the selected limits.");
    }

    // Admission may wait on a busy CPU. A grant needs an actual free slot and can only
    // use rates from the accepted quote, even after the job changes provider or processor.
    internal sealed class Election(RunContext run, string owner, long requiredRam, long requiredDisk,
        double network, double compute, decimal safety, RegionDemand demand, RateCard rates,
        decimal maximum, bool phonesAllowed)
    {
        private readonly KernelProfileDto _profile = demand.Profile ?? KernelRuntimeDto.Current.Profile;
        private readonly FrozenPrice _cpu = run.PriceForTarget(rates.Compute(1, demand.Ram, 0, false, false));
        private readonly FrozenPrice? _gpu = TrainingBilling.AllowsRegion(Processor.Gpu, demand.Work.Phase)
            ? run.PriceForTarget(rates.Compute(1, demand.Ram, demand.Ram, true, false)) : null;
        private readonly FrozenPrice? _npu = TrainingBilling.AllowsRegion(Processor.Npu, demand.Work.Phase)
            ? run.PriceForTarget(rates.Compute(1, demand.Ram, 0, false, true)) : null;
        private (bool Queued, double Seconds, decimal Debit, Guid Device) _score;
        internal RegionPlacement? Best { get; private set; }
        internal WorkerOffers.Offer? Winner { get; private set; }
        internal double AvailableTops { get; private set; }

        internal void Consider(WorkerOffers.Offer pc)
        {
            if (pc.ProtocolVersion != HardwareCapabilitiesDto.ProfileProtocol ||
                requiredRam > pc.Ram * safety || requiredDisk > pc.Disk * safety ||
                network > (pc.Network ?? 0)) return;
            var hardware = LiveWorkers.CapabilitiesFor(pc.Id, pc.Owner, pc.ConnectionId);
            if (hardware?.Engines == null) return;
            var work = demand.Work;
            bool portable = hardware.Engines.PortableRegions;
            if (demand.IsTraining && !demand.Qualified(hardware, Processor.Cpu)) return;
            if (portable ? !phonesAllowed || work.PortableProfile != WorkerEngineProfileDto.PortableRegionProfile ||
                    !work.FitsPortableRegion() || demand.Profile != null && demand.Profile != KernelProfileDto.ManagedRegion ||
                    demand.SourceBytes - demand.InputBytes > RegionProgramLimits.GraphBytes ||
                    demand.InputBytes > RegionProgramLimits.TensorBytes + RegionProgramLimits.Ports * 192 ||
                    demand.TransferBytes - demand.SourceBytes > RegionProgramLimits.TensorBytes + RegionProgramLimits.Ports * 192 :
                !hardware.Engines.OnnxInference || hardware.KernelRuntime?.Supports(_profile) != true)
                return;

            if (TrainingBilling.AllowsRegion(Processor.Cpu, work.Phase))
                Compare(_cpu, false, false, hardware.CpuEstimatedTops);
            if (portable || pc.Busy || _profile.CpuOnly || !work.Float32Only ||
                hardware.Engines.AcceleratorsAllowed != true) return;
            if (_gpu != null && pc.Gpu && pc.Provider == "gpu" && hardware.Engines.GpuVerified &&
                demand.Ram <= pc.Video * safety && (!pc.UnifiedMemory ||
                    decimal.Ceiling(requiredRam / safety) + decimal.Ceiling(demand.Ram / safety) <= pc.Ram))
                Compare(_gpu, true, false, hardware.GpuEstimatedTops);
            // An INT8-only probe reports NpuVerified without an FP32 measurement.
            if (_npu != null && pc.Npu && hardware.NpuVerified && hardware.NpuEstimatedTops > 0 &&
                (pc.Provider == "npu" || pc.Provider == "gpu"))
                Compare(_npu, false, true, hardware.NpuEstimatedTops);

            void Compare(FrozenPrice price, bool useGpu, bool useNpu, double? measured)
            {
                if (price.Maximum > maximum || !pc.Eligible(owner, run.Personal, run.Mixed, price.ConservativeHourly) ||
                    compute > 0 && compute > (measured ?? 0) - pc.UsedTops ||
                    (useGpu || useNpu) && !(measured > 0)) return;
                var rate = measured is > 0 ? measured.Value : .05;
                var timings = hardware.Engines.OnnxTimings;
                if (demand.IsTraining)
                {
                    if (!demand.Qualified(hardware, useGpu ? Processor.Gpu : useNpu ? Processor.Npu : Processor.Cpu))
                        return;
                    timings = work.Phase == "forward" ? hardware.Engines.TrainingTimings?.Forward :
                        hardware.Engines.TrainingTimings?.Backward;
                    price = price with { RegionPhase = work.Phase };
                }
                var seconds = Estimate(work, demand.TransferBytes, pc, rate, useGpu, useNpu, timings);
                var rank = (pc.Busy, seconds, pc.Owner == owner ? 0m : price.Maximum, pc.Id);
                if (!double.IsFinite(seconds) || Best != null && rank.CompareTo(_score) >= 0) return;
                _score = rank;
                Winner = pc;
                AvailableTops = Math.Max(0, (measured ?? 0) - pc.UsedTops);
                var profile = useGpu || useNpu ? _profile : _profile with
                {
                    CpuOnly = true, Operators = _profile.Operators | KernelProfileDto.SpecializedShapes
                };
                Best = new(pc.Busy ? null : pc.Id, useGpu, useNpu, price, profile,
                    portable ? work.PortableProfile : null);
            }
        }
    }

    // Cold-session estimates in seconds. Missing CPU throughput, bandwidth or latency uses a
    // conservative prior. Client hints affect ranking only, never the invoice or lease size.
    private static double Estimate(RegionWorkload work, long bytes, WorkerOffers.Offer pc, double tops,
        bool gpu, bool npu, OnnxTimingsDto? timings)
    {
        double memory = work.TensorBytes / ((pc.Bandwidth is > 0 ? pc.Bandwidth.Value : 10) * 1e9);
        double compile = npu ? .025 + work.Steps * .00035 : gpu ? .005 + work.Steps * .0002 : work.Steps * .00002;
        double network = GraphRanking.TransferSeconds(bytes, pc.Network, pc.Latency);
        double copies = gpu && !pc.UnifiedMemory ? bytes / 12e9 : 0;
        var samples = npu ? timings?.Npu : gpu ? timings?.Gpu : timings?.Cpu;
        return network + RegionCalibration.EstimateSeconds(work.Arithmetic, samples, work.Operations, work.TensorBytes,
            tops * 1e12, compile, copies, gpu || npu, memory);
    }
}
