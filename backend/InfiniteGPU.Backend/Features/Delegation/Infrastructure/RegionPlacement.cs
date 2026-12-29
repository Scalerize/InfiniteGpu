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
        await foreach (var offer in WorkerOffers.ReadAsync(db, since, [], request, ct)) election.Consider(offer);
        return election.Best ?? throw new AdmissionException(409, "No connected worker can run this region within the selected limits.");
    }

    // Admission may wait on a busy CPU. A grant needs an actual free slot and can only
    // use rates from the accepted quote, even after the job changes provider or processor.
    internal sealed class Election(RunContext run, string owner, long requiredRam, long requiredDisk,
        double network, double compute, decimal safety, RegionDemand demand, RateCard rates,
        decimal maximum, bool phonesAllowed)
    {
        private readonly KernelProfileDto _profile = demand.RequiredProfile;
        private readonly FrozenPrice? _cpu = TrainingBilling.AllowsRegion(Processor.Cpu, demand.Work.Phase)
            ? run.PriceForTarget(rates.Compute(1, demand.Ram, 0, false, false)) : null;
        private readonly FrozenPrice? _gpu = TrainingBilling.AllowsRegion(Processor.Gpu, demand.Work.Phase)
            ? run.PriceForTarget(rates.Compute(1, demand.Ram, demand.Ram, true, false)) : null;
        private readonly FrozenPrice? _npu = TrainingBilling.AllowsRegion(Processor.Npu, demand.Work.Phase)
            ? run.PriceForTarget(rates.Compute(1, demand.Ram, 0, false, true)) : null;
        private (bool Queued, double Seconds, decimal Debit, Guid Device) _score;
        internal RegionPlacement? Best { get; private set; }
        internal WorkerOffers.Offer? Winner { get; private set; }
        internal double AvailableTops { get; private set; }

        internal void Consider(WorkerOffers.Offer offer)
        {
            if (offer.ProtocolVersion != HardwareCapabilitiesDto.ProfileProtocol ||
                requiredRam > offer.Ram * safety || requiredDisk > offer.Disk * safety ||
                network > (offer.Network ?? 0)) return;
            var hardware = LiveWorkers.CapabilitiesFor(offer.Id, offer.Owner, offer.ConnectionId);
            if (hardware?.Engines is not { } engines ||
                !demand.Accepts(hardware, phonesAllowed, out var portableProfile)) return;

            var work = demand.Work;
            var accelerators = WorkerAccelerators.For(hardware);
            var timings = work.Phase switch
            {
                "forward" => engines.TrainingTimings?.Forward,
                "backward" => engines.TrainingTimings?.Backward,
                _ => engines.OnnxTimings
            };
            Compare(Processor.Cpu, hardware.CpuEstimatedTops);
            if (offer.Busy || _profile.CpuOnly || !work.Float32Only ||
                work.TensorBytes > accelerators.MaxTensorBytes || !accelerators.Gpu && !accelerators.Npu) return;

            var room = offer.Ram - decimal.Ceiling(requiredRam / safety);
            var available = AutomaticOnnx.Available(hardware, accelerators, room, offer.Video, demand.Ram, safety,
                offer.UnifiedMemory, offer.UsedTops, compute);
            if (offer.Gpu && offer.Provider == "gpu" && available.Gpu)
                Compare(Processor.Gpu, hardware.GpuEstimatedTops);
            if (offer.Npu && offer.Provider is "gpu" or "npu" && available.Npu)
                Compare(Processor.Npu, hardware.NpuEstimatedTops);

            void Compare(Processor processor, double? measured)
            {
                // Optional acceleration changes the predicted duration only. The lease guarantees
                // the fallback processor, including its price, throughput and training rights.
                var guaranteed = accelerators.Optional ? Processor.Cpu : processor;
                var price = guaranteed switch
                {
                    Processor.Cpu => _cpu,
                    Processor.Gpu => _gpu,
                    Processor.Npu => _npu,
                    _ => null
                };
                var capacity = guaranteed == Processor.Cpu ? hardware.CpuEstimatedTops : measured;
                double remaining = Math.Max(0, (capacity ?? 0) - offer.UsedTops);
                if (price == null || price.Maximum > maximum || compute > remaining ||
                    !offer.Eligible(owner, run.Personal, run.Mixed, price.ConservativeHourly) ||
                    demand.IsTraining && !demand.Qualified(hardware, guaranteed)) return;

                double rate = measured is > 0 ? measured.Value : .05;
                var seconds = Estimate(work, demand.TransferBytes, offer, rate, processor, timings);
                var rank = (offer.Busy, seconds, offer.Owner == owner ? 0m : price.Maximum, offer.Id);
                if (!double.IsFinite(seconds) || Best != null && rank.CompareTo(_score) >= 0) return;
                _score = rank;
                Winner = offer;
                AvailableTops = remaining;
                if (demand.IsTraining) price = price with { RegionPhase = work.Phase };
                var profile = guaranteed == Processor.Cpu ? _profile with
                {
                    CpuOnly = true, Operators = _profile.Operators | KernelProfileDto.SpecializedShapes
                } : _profile;
                Best = new(offer.Busy ? null : offer.Id, guaranteed == Processor.Gpu,
                    guaranteed == Processor.Npu, price, profile, portableProfile);
            }
        }
    }

    // Cold-session estimates in seconds. Missing CPU throughput, bandwidth or latency uses a
    // conservative prior. Client hints affect ranking only, never the invoice or lease size.
    private static double Estimate(RegionWorkload work, long bytes, WorkerOffers.Offer offer, double tops,
        Processor processor, OnnxTimingsDto? timings)
    {
        double memory = work.TensorBytes / ((offer.Bandwidth is > 0 ? offer.Bandwidth.Value : 10) * 1e9);
        var (compile, samples) = processor switch
        {
            Processor.Gpu => (.005 + work.Steps * .0002, timings?.Gpu),
            Processor.Npu => (.025 + work.Steps * .00035, timings?.Npu),
            _ => (work.Steps * .00002, timings?.Cpu)
        };
        double network = GraphRanking.TransferSeconds(bytes, offer.Network, offer.Latency);
        double copies = processor == Processor.Gpu && !offer.UnifiedMemory ? bytes / 12e9 : 0;
        return network + RegionCalibration.EstimateSeconds(work.Arithmetic, samples, work.Operations, work.TensorBytes,
            tops * 1e12, compile, copies, processor != Processor.Cpu, memory);
    }
}
