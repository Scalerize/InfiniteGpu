using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using InfiniteGPU.Backend.Features.Artifacts.Application;
using InfiniteGPU.Backend.Features.Delegation.Infrastructure;
using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Backend.Features.Pricing.Domain;
using InfiniteGPU.Backend.Features.Subtasks;
using InfiniteGPU.Backend.Features.Tasks.Application;
using RegionTask = InfiniteGPU.Backend.Features.Tasks.Endpoints.TaskEndpoints.CreateTaskRequest;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private static HardwareCapabilitiesDto MeasuredPhases(bool reverse)
    {
        var baseOffer = Hardware(execution: "gpu") with
        {
            LogicalRegionPhases = true, AutomaticOnnx = true,
            NpuName = "NPU", NpuVerified = true, NpuEstimatedTops = 20
        };
        var cpu = SampleTiming("MatMul", 4_000_000);
        var fast = SampleTiming("MatMul", 20_000);
        var gpu = new OnnxTimingsDto([cpu], [fast], []);
        var npu = new OnnxTimingsDto([cpu], [], [fast]);
        return baseOffer with
        {
            Engines = Present(baseOffer.Engines) with
            {
                // Inference deliberately prefers a different processor than forward.
                OnnxTimings = reverse ? gpu : npu,
                TrainingTimings = reverse ? new(npu, gpu) : new(gpu, npu)
            }
        };
    }

    private async Task CheckPhaseElectionAsync(AppDbContext db, TaskAssignmentService service, HttpClient http,
        string token, RegionBlobHeaders fixture, IProviderArtifactVerifier verifier)
    {
        var rates = new RateCard { GpuMultiplier = 2m, NpuMultiplier = 3m };
        var limits = new RegionQuoteRequest(2, 256, 300, new string('d', 64))
        {
            TrainingPhases = true, MaxOperations = 2
        };
        var work = RegionHint(LargeWork) with
        {
            Arithmetic = default(Fp32Workload).Add("MatMul", LargeWork), TensorBytes = 4096
        };
        await CheckPhaseCoverageAsync(db, rates, work);
        foreach (var (path, target) in new[] { ("/api/tasks/", RunTarget.Network), ("/api/personal/tasks/", RunTarget.Personal),
                     ("/api/mixed/tasks/", RunTarget.Mixed) })
        {
            bool own = target == RunTarget.Personal;
            string owner = own ? Requester : Provider;
            await SetBalanceAsync(db, own ? 0m : 100m);
            var hardware = MeasuredPhases(own);
            var name = "measured-phases-" + target;
            var worker = await ConnectAsync(db, name, owner, hardware);
            LiveWorkers.Register(worker);
            try
            {
                using var offer = await HostRequestAsync(http, path + "region-quote", token, limits);
                Require(offer.IsSuccessStatusCode);
                var quote = Present(await offer.Content.ReadFromJsonAsync<RegionQuoteDto>(_ct));
                decimal ceiling = own ? 0m : rates.Compute(1, ElectionMemory, 0, false, true).Maximum;
                Require(quote.TrainingPhases && quote.UnitPriceUsd == FrozenPrice.Usd(ceiling) &&
                    quote.MaximumUsd == FrozenPrice.Usd(2 * ceiling));
                foreach (string phase in new[] { "forward", "backward" })
                {
                    bool forward = phase == "forward";
                    bool gpu = forward != own;
                    string chip = gpu ? "gpu" : "npu";
                    var task = NewRegion();
                    Guid id = task.InitialSubtaskId!.Value;
                    var submission = new RegionSubmission<RegionTask>(quote.QuoteId, forward ? 1 : 2, 32, task,
                        work with { Phase = phase });
                    using var response = await HostRequestAsync(http, path + "region", token, submission);
                    Require(response.StatusCode == HttpStatusCode.Created, $"{target} {phase} submit {response.StatusCode}");
                    var price = rates.Compute(1, ElectionMemory, gpu ? ElectionMemory : 0, gpu, !gpu);
                    decimal maximum = own ? 0m : price.Maximum;
                    var hold = maximum + (forward ? ceiling : 0m);
                    Require((await FinancialStateAsync(db)).Reserved == hold);
                    var grant = (await service.ReserveConnectedAsync(_ct)).Single();
                    Require(grant.Subtask.Id == id);
                    var dto = SubtaskMapping.CreateDto(grant.Subtask);
                    var lease = Lease(grant);
                    Require(lease.DeviceId == worker.Id && dto.ExecutionSpec?.RegionPhase == phase &&
                        dto.ExecutionSpec.KernelProfile?.CpuOnly == false && dto.ExecutionSpec.PortableProfile == null &&
                        dto.ResourceRequirements.RequiresGpu == gpu && dto.ResourceRequirements.RequiresNpu != gpu &&
                        dto.ResourceRequirements.VideoMemoryBytes == (gpu ? ElectionMemory : 0));

                    // Replace the profile in the same SQL clock tick, on the same connection.
                    // Identical device flags and a valid opposite-phase probe cannot renew it.
                    async Task Refresh(HardwareCapabilitiesDto update)
                    {
                        worker = Present(await database.Registry(db).JoinAsync(owner, name, worker.ConnectionId, update, _ct));
                        LiveWorkers.Register(worker);
                    }
                    await Refresh(MeasuredPhases(!own));
                    Require(await service.UpdateProgressAsync(lease, 5, _ct) == null);
                    await Refresh(hardware);
                    Require(await service.UpdateProgressAsync(lease, 5, _ct) != null);
                    Advance(2);
                    var result = PhaseReport(task.TaskId, lease, phase, chip, 8192, !gpu);
                    foreach (var invalid in new[]
                    {
                        PhaseReport(task.TaskId, lease, phase),
                        PhaseReport(task.TaskId, lease, phase, gpu ? "npu" : "gpu", 8192, gpu),
                        PhaseReport(task.TaskId, lease, forward ? "backward" : "forward", chip, 8192, !gpu),
                        PhaseReport(task.TaskId, lease, "optimizer", chip, 8192, !gpu),
                        PhaseReport(task.TaskId, lease, null, chip, 8192, !gpu),
                        PhaseReport(task.TaskId, lease, phase, chip, 8192, gpu),
                        PhaseReport(task.TaskId, lease, phase, chip, 0, !gpu),
                        PhaseReport(task.TaskId, lease, phase, chip, ElectionMemory + 1, !gpu),
                        PhaseReport(task.TaskId, lease, phase, chip, 8192, !gpu, working: 0),
                        PhaseReport(task.TaskId, lease, phase, chip, 8192, !gpu, working: ElectionMemory + 1),
                        PhaseReport(task.TaskId, lease, phase, chip, 8192, !gpu, compute: 0),
                        PhaseReport(task.TaskId, lease, phase, chip, 8192, !gpu, compute: 2),
                        PhaseReport(task.TaskId, lease, phase, chip, 8192, !gpu, units: 1),
                        PhaseReport(task.TaskId, lease, phase, chip, 8192, !gpu, digest: "bad")
                    })
                        Require(await service.CompleteSubtaskAsync(lease, invalid, _ct) == null);
                    foreach (var state in new[] { "unversioned", "expired", "deleted", "resized" })
                    {
                        fixture.OutputState = state;
                        Require(await service.CompleteSubtaskAsync(lease, result, _ct) == null,
                            $"{target} {phase} accepted {state} output");
                    }
                    fixture.OutputState = null;
                    Require((await FinancialStateAsync(db)).Reserved == hold);
                    Require(Present(await service.CompleteSubtaskAsync(lease, result, _ct)).TaskCompleted);
                    Require(Present(await service.CompleteSubtaskAsync(lease, result, _ct)).Replay);
                    var settled = await SettlementForRun(db, Requester, task.TaskId, _ct);
                    Require(settled.Maximum == maximum && settled.Debited <= maximum && settled.Debited == settled.Charge &&
                        settled.Debits == (own ? 0 : 1) && settled.Credits == settled.Debits &&
                        (own || settled.Debited > 0 && settled.Paid > 0));
                    using var receiptRequest = await HostRequestAsync(http, $"/api/tasks/{task.TaskId:D}/receipt", token);
                    Require(receiptRequest.IsSuccessStatusCode, $"{target} {phase} receipt {receiptRequest.StatusCode}");
                    var receipt = Present(await receiptRequest.Content.ReadFromJsonAsync<TaskReceiptDto>(RegionJson, _ct));
                    Require(receipt.Lines is [{ Phase: "inference", PortableProfile: null } line] &&
                        line.RegionPhase == phase && line.Engine == chip && settled.Charge is decimal charge &&
                        line.ChargedUsd == FrozenPrice.Usd(charge));
                    Console.WriteLine($"PASS measured {target} {phase} {chip}, fresh profile, placement, memory, storage, replay and frozen debit.");
                }
                Require((await FinancialStateAsync(db)).Reserved == 0);
            }
            finally
            {
                fixture.OutputState = null;
                LiveWorkers.Remove(worker);
            }
        }
        await CheckLostPhaseProofAsync(db, service, verifier, http, token, rates, limits,
            work with { Phase = "forward" });
    }

    private async Task CheckLostPhaseProofAsync(AppDbContext db, TaskAssignmentService service,
        IProviderArtifactVerifier verifier, HttpClient http,
        string token, RateCard rates, RegionQuoteRequest limits, RegionWorkload work)
    {
        await SetBalanceAsync(db, 100m);
        const string name = "phase-proof-recovery";
        var hardware = MeasuredPhases(false);
        var pc = await ConnectAsync(db, name, Provider, hardware);
        LiveWorkers.Register(pc);
        try
        {
            using var offer = await HostRequestAsync(http, "/api/tasks/region-quote", token, limits);
            Require(offer.IsSuccessStatusCode);
            var quote = Present(await offer.Content.ReadFromJsonAsync<RegionQuoteDto>(_ct));
            var job = NewRegion();
            var submission = new RegionSubmission<RegionTask>(quote.QuoteId, 1, 32, job, work);
            using var response = await HostRequestAsync(http, "/api/tasks/region", token, submission);
            Require(response.StatusCode == HttpStatusCode.Created);
            var first = Present(await service.AcceptSubtaskAsync(job.InitialSubtaskId!.Value, Provider, pc.Id, _ct));
            Require(SubtaskMapping.CreateDto(first.Subtask).ResourceRequirements.RequiresGpu);
            var stale = Lease(first);
            Advance(2);
            var report = PhaseReport(job.TaskId, stale, "forward", "gpu", 8192);
            // Replace the probes after both lease reads, just before completion takes
            // the parent lock. Preserve connection, timestamp and all capability flags.
            var swapped = JsonSerializer.Serialize(MeasuredPhases(true), JsonSerializerOptions.Web);
            var guard = new BeforeReservationWrite(async () =>
                Require(await db.Devices.Where(d => d.Id == pc.Id).ExecuteUpdateAsync(setters =>
                    setters.SetProperty(d => d.HardwareCapabilitiesJson, swapped), _ct) == 1));
            await using (var racing = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>(database.DbOptions)
                .UseModel(db.Model).AddInterceptors(guard).Options))
                Require(await database.Service(racing, artifacts: verifier).CompleteSubtaskAsync(stale, report, _ct) == null && guard.Ran);
            Require(await service.UpdateProgressAsync(stale, 5, _ct) == null);
            Console.WriteLine("PASS concurrent phase probe swap before SQL completion invalidates the settlement.");
            var cpuOnly = hardware with { Engines = Present(hardware.Engines) with { TrainingTimings = null } };
            pc = Present(await database.Registry(db).JoinAsync(Provider, name, pc.ConnectionId, cpuOnly, _ct));
            LiveWorkers.Register(pc);
            Require(await service.UpdateProgressAsync(stale, 5, _ct) == null);
            Require(await service.CompleteSubtaskAsync(stale, report, _ct) == null);
            Require(await SettlementForRun(db, Requester, job.TaskId, _ct) is { Debits: 0, Credits: 0 });

            Advance(_limits.LeaseSeconds + 1);
            var retry = (await service.RecoverExpiredAsync(_ct)).Single();
            Require(retry.WasReassigned && retry.Subtask.TaskId == job.TaskId);
            Advance(_limits.SweepSeconds + 1);
            pc = await ConnectAsync(db, name, Provider, cpuOnly);
            LiveWorkers.Register(pc);
            var resumed = Present(await service.AcceptSubtaskAsync(retry.Subtask.Id, Provider, pc.Id, _ct));
            var dto = SubtaskMapping.CreateDto(resumed.Subtask);
            Require(dto.ExecutionSpec?.RegionPhase == "forward" && dto.ExecutionSpec.KernelProfile?.CpuOnly == true &&
                !dto.ResourceRequirements.RequiresGpu && !dto.ResourceRequirements.RequiresNpu);
            var next = Lease(resumed);
            Advance(2);
            Require(await service.CompleteSubtaskAsync(stale, report, _ct) == null);
            Require(Present(await service.CompleteSubtaskAsync(next, PhaseReport(job.TaskId, next, "forward"), _ct)).TaskCompleted);
            var settled = await SettlementForRun(db, Requester, job.TaskId, _ct);
            Require((await FinancialStateAsync(db)).Reserved == rates.Compute(1, ElectionMemory, 0, false, true).Maximum);
            using var close = await HostRequestAsync(http, "/api/tasks/region-close", token, new RegionCloseRequest(quote.QuoteId));
            Require(close.StatusCode == HttpStatusCode.NoContent);
            Require(settled.Maximum == rates.Compute(1, ElectionMemory, 0, false, false).Maximum &&
                settled is { Debits: 1, Credits: 1 } && settled.Charge == settled.Debited && settled.Debited > 0 &&
                (await FinancialStateAsync(db)).Reserved == 0);
            Console.WriteLine("PASS revoked GPU training probe blocks heartbeat and output, fresh CPU grant preserves phase and debits once.");
        }
        finally { LiveWorkers.Remove(pc); }
    }

    private async Task CheckPhaseCoverageAsync(AppDbContext db, RateCard rates, RegionWorkload work)
    {
        var hardware = MeasuredPhases(false);
        var engines = Present(hardware.Engines);
        var phases = Present(engines.TrainingTimings);
        var forward = Present(phases.Forward);
        var sample = forward.Gpu.Single();
        foreach (var incomplete in new[]
        {
            forward with { Gpu = [sample with { LargeRun = 0 }] },
            forward with { Gpu = [sample with { SmallRun = 0 }] },
            forward with { Gpu = [sample with { SmallWork = SmallWork + 1 }] },
            forward with { Cpu = [sample with { Operation = "Gemm" }] },
            forward with { Gpu = [sample, sample] }
        })
            Require(!WorkerRegistration.IsCurrent(hardware with
            {
                Engines = engines with { TrainingTimings = new(incomplete, null) }
            }));
        Require(!WorkerRegistration.IsCurrent(hardware with { LogicalRegionPhases = false }));
        Require(!WorkerRegistration.IsCurrent(hardware with { Engines = engines with { AcceleratorsAllowed = false } }));
        Require(!WorkerRegistration.IsCurrent(hardware with { DeviceKind = ClientDeviceKind.Phone,
            OperatingSystem = DeviceOperatingSystem.Android }));
        var pc = await ConnectAsync(db, "phase-requirements", Provider, hardware);
        LiveWorkers.Register(pc);
        try
        {
            var run = new RunContext { Target = RunTarget.Network };
            var job = Jobs();
            async Task<RegionPlacement> Select(RegionWorkload hint) =>
                await RegionPlacement.SelectAsync(db, run, job, new(), rates, ElectionMemory, 128, hint, _limits, _ct);
            Require((await Select(work)).Npu);
            Require((await Select(work with { Phase = "forward" })).Gpu);
            Require((await Select(work with { Phase = "backward" })).Npu);
            foreach (var fallback in new[]
            {
                work with { Arithmetic = default },
                work with { Float32Only = false },
                work with { Arithmetic = new(LargeWork - 1, 1, 0, 0, 0) }
            })
            {
                var placement = await Select(fallback with { Phase = "forward" });
                Require(placement.Profile.CpuOnly && !placement.Npu && !placement.Gpu);
            }
            pc = await ConnectAsync(db, "phase-requirements", Provider, hardware with
            {
                Engines = engines with { TrainingTimings = new(null, phases.Backward) }
            });
            LiveWorkers.Register(pc);
            Require((await Select(work with { Phase = "forward" })).Profile.CpuOnly);
            Require((await Select(work with { Phase = "backward" })).Npu);
            Console.WriteLine("PASS phase qualification requires matching phase, device, CPU sizes, consent and all arithmetic families.");
        }
        finally { LiveWorkers.Remove(pc); }
    }
}
