using System.Net;
using System.Net.Http.Json;
using InfiniteGPU.Backend.Features.Artifacts.Domain;
using InfiniteGPU.Backend.Features.Pricing.Domain;
using InfiniteGPU.Backend.Features.Subtasks;
using InfiniteGPU.Backend.Features.Tasks.Application;
using InfiniteGPU.Runtime;
using RegionTask = InfiniteGPU.Backend.Features.Tasks.Endpoints.TaskEndpoints.CreateTaskRequest;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private static void TrainingPhasePrices(RateCard rates)
    {
        TrainingCompilationChecks.Run(rates);
        static void Denied<T>(Action action) where T : Exception
        {
            try { action(); }
            catch (T) { return; }
            throw new InvalidOperationException("Unqualified training price accepted.");
        }
        static Line Settle(FrozenPrice price, Meter meter) =>
            UsefulWork.Settle(price, [new Contribution(Guid.NewGuid(), meter)]).Single();

        foreach (var device in Enum.GetValues<Processor>())
        {
            bool cpu = device == Processor.Cpu;
            bool pure = device is Processor.Cpu or Processor.Gpu or Processor.Npu;
            Require(TrainingBilling.MayQuoteRegion(device, true) == pure);
            foreach (string phase in new[] { "forward", "backward" })
                Require(TrainingBilling.AllowsRegion(device, phase) == pure);
            Require(!TrainingBilling.AllowsRegion(device, "optimizer"));
            foreach (string family in new[] { "onnx", "language" })
            {
                Require(TrainingBilling.AllowsStep(device, family) == cpu);
                if (device is Processor.Gpu or Processor.Npu)
                    Denied<NotSupportedException>(() => rates.Compute(1, GiB, 0,
                        device == Processor.Gpu, device == Processor.Npu, true, family));
            }
            Require(!TrainingBilling.AllowsStep(device, "unknown"));
        }
        Denied<NotSupportedException>(() => rates.Compute(1, GiB, 1, false, false, true));

        var training = rates.Compute(1, GiB, 0, false, false, true, "onnx");
        var decoder = rates.Compute(1, GiB, 0, false, false, true, "language");
        Require(FrozenPrice.Restore(training.Freeze()).TrainingSource == "onnx" &&
            FrozenPrice.Restore(decoder.Freeze()).TrainingSource == "language");
        var projected = new Meter("cpu", 1, GiB, GiB, false, Input: 1, Phase: "language-stage");
        var worker = new Meter("cpu", 1, GiB, 0, false, Input: 1, Phase: "training");
        Denied<InvalidDataException>(() => Settle(training with { TrainingSource = null }, worker));
        Denied<InvalidDataException>(() => Settle(decoder with { TrainingSource = null }, projected));
        Denied<InvalidDataException>(() => Settle(training, projected with { VideoBytes = 0 }));
        Denied<InvalidDataException>(() => Settle(decoder, worker));
        var line = Settle(decoder, projected);
        var baseline = Settle(decoder, projected with { VideoBytes = 0 });
        Require(line.Engine == "cpu" && line.VideoFraction == 0 && line.Factor == baseline.Factor &&
            line.Debit == baseline.Debit && line.Credit == baseline.Credit && line.Debit > 0);

        var region = rates.Compute(1, GiB, 0, false, false);
        foreach (string engine in new[] { "gpu", "npu" })
        {
            var accelerator = rates.Compute(1, GiB, engine == "gpu" ? GiB : 0, engine == "gpu", engine == "npu");
            foreach (string logical in new[] { "forward", "backward" })
            {
                var report = new Meter(engine, 1, GiB, GiB, engine == "npu") { RegionPhase = logical };
                Denied<InvalidDataException>(() => Settle(accelerator, report));
                Denied<InvalidDataException>(() => Settle(region, report));
                Denied<InvalidDataException>(() => Settle(region, report with { Engine = "cpu" }));
                var authorized = accelerator with { RegionPhase = logical };
                Denied<InvalidDataException>(() => Settle(authorized, report));
                var confirmed = report with { VerifiedRegionOutputs = true };
                Require(Settle(authorized, confirmed).Debit > 0);
                Denied<InvalidDataException>(() => Settle(accelerator, confirmed));
                Denied<InvalidDataException>(() => Settle(authorized, confirmed with { RegionPhase = null }));
                Denied<InvalidDataException>(() => Settle(authorized, confirmed with { RegionPhase = "optimizer" }));
                Denied<InvalidDataException>(() => Settle(authorized, confirmed with { Shared = !confirmed.Shared }));
                Denied<InvalidDataException>(() => Settle(authorized, confirmed with { VideoBytes = 0 }));
                Denied<InvalidDataException>(() => Settle(authorized, confirmed with { VideoBytes = GiB + 1 }));
                Denied<InvalidDataException>(() => Settle(authorized, confirmed with { Input = 1 }));
                Denied<InvalidDataException>(() => Settle(authorized, confirmed with { Phase = "training-step" }));
            }
            foreach (string phase in new[] { "training", "training-stage", "training-step", "training-aggregate" })
            {
                var report = new Meter(engine, 1, GiB, GiB, false, Phase: phase);
                Denied<InvalidDataException>(() => Settle(training, report));
                Denied<InvalidDataException>(() => Settle(accelerator, report));
                Denied<InvalidDataException>(() => Settle(training, report with { Engine = "cpu" }));
            }
            Denied<InvalidDataException>(() => Settle(decoder, projected with { Engine = engine }));
            var forged = decoder with { Profile = accelerator.Profile, VideoBytes = accelerator.VideoBytes };
            Denied<InvalidDataException>(() => Settle(forged, projected));
        }
        Console.WriteLine("PASS qualified pure phases only, CPU-only training steps, frozen projections without premium, unverified meters refused.");
    }

    private SubmitResultDto PhaseReport(Guid id, WorkerLease lease, string? phase, string engine = "cpu",
        long video = 0, bool shared = false, long working = 1 << 20, double compute = .5,
        int units = 0, string? digest = null)
    {
        var file = ArtifactReference.Create(id, lease.SubtaskId, TaskUploadFileType.Output, "y", "npy");
        return new()
        {
            SubtaskId = lease.SubtaskId, LeaseId = lease.LeaseId, CompletedAtUtc = database.Clock.GetUtcNow(),
            Metrics = new() { Device = engine, DurationSeconds = 1, ComputeSeconds = compute, WorkingBytes = working,
                InputUnits = units, RegionPhase = phase, AcceleratorBytes = video, SharedMemory = shared },
            Outputs = new[] { TensorFileResult.Create("y", file, digest ?? new string('b', 64), "Binary", "npy") }
        };
    }

    private async Task CheckLogicalPhasesAsync(AppDbContext db, TaskAssignmentService service,
        HttpClient http, string token, string priceReviewer, RateCard rates)
    {
        const string path = "/api/tasks/";
        var limits = new RegionQuoteRequest(2, 256, 300, new string('c', 64)) { TrainingPhases = true };
        TrainingPhasePrices(rates);
        // Quote-only checks use a separate account. The requester reaches its exact
        // issuance limit during the later cancellation and expiration scenarios.
        var saved = (rates.RamMultiplier, rates.CpuMultiplier, rates.GpuMultiplier, rates.NpuMultiplier);
        try
        {
            rates.GpuMultiplier = 10;
            rates.NpuMultiplier = 10;
            foreach (bool memory in new[] { true, false })
            {
                rates.RamMultiplier = memory ? 3 : 1;
                rates.CpuMultiplier = memory ? 1 : 3;
                decimal eligible = Math.Max(rates.Compute(1, 1, 1, true, false).Maximum,
                    rates.Compute(1, 1, 0, false, true).Maximum);
                using var response = await HostRequestAsync(http, path + "region-quote", priceReviewer, limits);
                Require(response.IsSuccessStatusCode);
                var price = Present(await response.Content.ReadFromJsonAsync<RegionQuoteDto>(_ct));
                Require(price.UnitPriceUsd == FrozenPrice.Usd(eligible) &&
                    price.MaximumUsd == FrozenPrice.Usd(2 * eligible) &&
                    eligible > rates.Compute(1, memory ? RateCard.StandardMemoryPerItem + 1 : 1, 0, false, false).Maximum);
            }
        }
        finally { (rates.RamMultiplier, rates.CpuMultiplier, rates.GpuMultiplier, rates.NpuMultiplier) = saved; }
        decimal standard = rates.Compute(1, 1, 0, false, false).Maximum;
        decimal large = rates.Compute(1, RateCard.StandardMemoryPerItem + 1, 0, false, false).Maximum;
        decimal ceiling = Math.Max(Math.Max(standard, large), Math.Max(rates.Compute(1, 1, 1, true, false).Maximum,
            rates.Compute(1, 1, 0, false, true).Maximum));
        foreach (var (prefix, expected) in new[] { ("/api/personal/tasks/", 0m), ("/api/mixed/tasks/", ceiling) })
        {
            using var response = await HostRequestAsync(http, prefix + "region-quote", priceReviewer, limits);
            Require(response.IsSuccessStatusCode);
            var price = Present(await response.Content.ReadFromJsonAsync<RegionQuoteDto>(_ct));
            Require(price.TrainingPhases && price.UnitPriceUsd == FrozenPrice.Usd(expected) &&
                price.MaximumUsd == FrozenPrice.Usd(2 * expected));
        }
        using var offer = await HostRequestAsync(http, path + "region-quote", token, limits);
        Require(offer.IsSuccessStatusCode);
        var quote = Present(await offer.Content.ReadFromJsonAsync<RegionQuoteDto>(_ct));
        Require(quote.TrainingPhases && quote.RegionReuseVersion == RegionSourceDigests.Version &&
            quote.UnitPriceUsd == FrozenPrice.Usd(ceiling) && quote.MaximumUsd == FrozenPrice.Usd(2 * ceiling));
        var sources = new RegionSourceDigests(new string('f', 64), [new string('a', 64)]);
        var hint = new RegionWorkload(1_000_000_000_000L, 4096, 2, true)
        {
            Phase = "forward", InputSha256 = new string('b', 64), Sources = sources
        };
        var first = new RegionSubmission<RegionTask>(quote.QuoteId, 1, 32, NewRegion(), hint);
        foreach (var invalid in new[] { hint with { Phase = "backward" }, hint with { Phase = "inference" },
            hint with { Phase = null }, hint with { Sources = null },
            hint with { PortableProfile = WorkerEngineProfileDto.PortableRegionProfile } })
        {
            using var bad = await HostRequestAsync(http, path + "region", token, first with { Workload = invalid });
            Require(bad.StatusCode == HttpStatusCode.UnprocessableEntity);
        }

        var hardware = Hardware(execution: "gpu", tops: .1) with
        {
            DeviceKind = ClientDeviceKind.Desktop, OperatingSystem = DeviceOperatingSystem.Windows,
            GpuName = "GPU", GpuEstimatedTops = 8, NpuName = "NPU", NpuVerified = true, NpuEstimatedTops = 50
        };
        var old = await ConnectAsync(db, "phase-not-advertised", Provider, hardware);
        var phone = ProfiledHardware() with { LogicalRegionPhases = true };
        Require(await database.Registry(db).JoinAsync(Provider, "phase-phone", "invalid-phase", phone, _ct) == null);
        LiveWorkers.Register(old);
        WorkerConnection? worker = null;
        try
        {
            using var denied = await HostRequestAsync(http, path + "region", token, first);
            Require(denied.StatusCode == HttpStatusCode.Conflict && (await FinancialStateAsync(db)).Reserved == 0);
            worker = await ConnectAsync(db, "phase-aware", Provider, hardware with { LogicalRegionPhases = true });
            LiveWorkers.Register(worker);
            foreach (var phase in new[] { "forward", "backward" })
            {
                var call = phase == "forward" ? first :
                    first with { Sequence = 2, Workload = hint with { Phase = phase }, Task = NewRegion() };
                if (phase == "backward")
                {
                    using var crossed = await HostRequestAsync(http, path + "region", token, call with
                    {
                        Workload = call.Workload! with { Reuse = new(first.Task.TaskId, true, [0]) }
                    });
                    Require(crossed.StatusCode == HttpStatusCode.PreconditionFailed,
                        "A forward file was reused by a backward grant.");
                }
                using var created = await HostRequestAsync(http, path + "region", token, call);
                Require(created.StatusCode == HttpStatusCode.Created, $"Admission of {phase} returned {created.StatusCode}.");
                var id = call.Task.TaskId;
                var work = call.Task.InitialSubtaskId!.Value;
                Require(await service.AcceptSubtaskAsync(work, Provider, old.Id, _ct) == null);
                var grant = Present(await service.AcceptSubtaskAsync(work, Provider, worker.Id, _ct));
                var assignment = SubtaskMapping.CreateDto(grant.Subtask);
                Require(assignment.ExecutionSpec is { RunMode: "inference", PortableProfile: null, RegionReuse: { } source } &&
                    assignment.ExecutionSpec.KernelProfile?.CpuOnly == true && !assignment.ResourceRequirements.ReservesAccelerator() &&
                    assignment.ExecutionSpec.RegionPhase == phase &&
                    source.Scope == RegionSourceDigests.ScopeFor(Guid.Parse(quote.QuoteId), phase));
                var lease = Lease(grant);
                Advance(2);
                SubmitResultDto Report(string? reported, string engine = "cpu", long video = 0, bool shared = false) =>
                    PhaseReport(id, lease, reported, engine, video, shared);
                Require(await service.CompleteSubtaskAsync(lease, Report(null), _ct) == null);
                Require(await service.CompleteSubtaskAsync(lease, Report(phase, "gpu"), _ct) == null);
                Require(await service.CompleteSubtaskAsync(lease, Report(phase, "npu"), _ct) == null);
                Require(await service.CompleteSubtaskAsync(lease, Report(phase, video: 1), _ct) == null);
                Require(await service.CompleteSubtaskAsync(lease, Report(phase, shared: true), _ct) == null);
                Require((await FinancialStateAsync(db)).Reserved == standard + (phase == "forward" ? ceiling : 0));
                Require(await service.CompleteSubtaskAsync(lease, Report(phase == "forward" ? "backward" : "forward"), _ct) == null);
                Require(Present(await service.CompleteSubtaskAsync(lease, Report(phase), _ct)).TaskCompleted);
                using var receiptRequest = await HostRequestAsync(http, $"{path}{id:D}/receipt", token);
                var receipt = Present(await receiptRequest.Content.ReadFromJsonAsync<TaskReceiptDto>(RegionJson, _ct));
                Require(receipt.Lines is [{ Phase: "inference", Engine: "cpu", PortableProfile: null } line] &&
                    line.RegionPhase == phase && receipt.Unit == "item" && receipt.ItemCount == 1 &&
                    receipt.ChargedUsd == line.ChargedUsd && receipt.ReservedUsd == FrozenPrice.Usd(0m));
                using var topologyRequest = await HostRequestAsync(http, $"{path}{id:D}/topology", token);
                var topology = Present(await topologyRequest.Content.ReadFromJsonAsync<TaskTopologyDto>(RegionJson, _ct));
                Require(topology.Nodes is [var node] && node.RegionPhase == phase && node.Phase == "inference");
                Console.WriteLine($"PASS region {phase} explicit quote, phase-aware desktop grant and receipt at inference rate.");
            }
            Require((await FinancialStateAsync(db)).Reserved == 0);
            Console.WriteLine("PASS maximum phase quote across authorized processors, missing probes keep physical CPU price in all destinations.");
        }
        finally
        {
            LiveWorkers.Remove(old);
            if (worker != null) LiveWorkers.Remove(worker);
        }
    }
}
