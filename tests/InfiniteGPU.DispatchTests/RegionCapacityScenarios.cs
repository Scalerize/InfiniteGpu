using System.Net;
using System.Net.Http.Json;
using InfiniteGPU.Backend.Features.Artifacts.Domain;
using InfiniteGPU.Backend.Features.Delegation.Infrastructure;
using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Backend.Features.Pricing.Domain;
using InfiniteGPU.Backend.Features.Subtasks;
using InfiniteGPU.Backend.Features.Tasks.Application;
using RegionTask = InfiniteGPU.Backend.Features.Tasks.Endpoints.TaskEndpoints.CreateTaskRequest;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    // All three workers stay online. Equal latency and a fixed 64 MOp MatMul
    // isolate the effects of the return link, grant limits and memory pressure.
    private static HardwareCapabilitiesDto CapacityOffer(string chip, bool unified)
    {
        var offer = Hardware(execution: chip, latency: 1, available: chip == "cpu" ? 10 * GiB : 4 * GiB);
        var cpu = SampleTiming("MatMul", chip == "cpu" ? 400_000 : 4_000_000);
        return offer with
        {
            AutomaticOnnx = chip != "cpu",
            NpuEstimatedTops = chip == "npu" ? 12 : null,
            NetworkDownloadMbps = 200, NetworkUploadMbps = 100,
            Engines = Present(offer.Engines) with
            {
                UnifiedMemory = unified,
                OnnxTimings = new([cpu], chip == "gpu" ? [SampleTiming("MatMul", 30_000)] : [],
                    chip == "npu" ? [SampleTiming("MatMul", 15_000)] : [])
            }
        };
    }

    private async Task CheckRegionCapacityAsync(AppDbContext db, TaskAssignmentService service,
        HttpClient http, string token)
    {
        const long output = 1 << 20;
        const long total = output + 64 + 32;
        var limits = new RegionQuoteRequest(1, total, 600, new string('a', 64)) { MaxOperations = 1 };
        var work = RegionHint(LargeWork) with
        {
            Arithmetic = default(Fp32Workload).Add("MatMul", LargeWork), TensorBytes = total
        };
        var card = new RateCard { GpuMultiplier = 2m, NpuMultiplier = 3m };
        foreach (var (path, target) in new[] { ("/api/tasks/", RunTarget.Network), ("/api/personal/tasks/", RunTarget.Personal),
                     ("/api/mixed/tasks/", RunTarget.Mixed) })
        {
            var run = new RunContext { Target = target };
            var unified = target != RunTarget.Network;
            await SetBalanceAsync(db, run.Personal ? 0m : 100m);
            var npu = await ConnectAsync(db, "capacity-npu-" + target, run.Personal ? Requester : Provider, CapacityOffer("npu", false));
            var gpu = await ConnectAsync(db, "capacity-gpu-" + target, run.Personal ? Requester : Other, CapacityOffer("gpu", unified));
            var cpu = await ConnectAsync(db, "capacity-cpu-" + target, target == RunTarget.Network ? EmptyWallet : Requester,
                CapacityOffer("cpu", false) with { PersonalOnly = target != RunTarget.Network });
            var registry = database.Registry(db);
            var devices = new[] { npu, gpu, cpu };
            var initial = Price(false, true);
            var accelerated = Price(true, false);
            var final = Price(false, false);
            decimal Price(bool video, bool neural) => run.PriceForTarget(
                card.Compute(1, ElectionMemory, video ? ElectionMemory : 0, video, neural)).Maximum;
            foreach (var device in devices) LiveWorkers.Register(device);
            try
            {
                using var offer = await HostRequestAsync(http, path + "region-quote", token, limits);
                Require(offer.IsSuccessStatusCode);
                var quote = Present(await offer.Content.ReadFromJsonAsync<RegionQuoteDto>(_ct));
                var submission = new RegionSubmission<RegionTask>(quote.QuoteId, 1, output, NewRegion(), work);
                using var response = await HostRequestAsync(http, path + "region", token, submission);
                Require(response.StatusCode == HttpStatusCode.Created, $"{target} submit {response.StatusCode}");
                var original = submission.Task.InitialSubtaskId!.Value;
                var task = submission.Task.TaskId;
                Require(await db.Subtasks.AsNoTracking().AnyAsync(s => s.Id == original && s.PreferredDeviceId == npu.Id &&
                    s.RequiresNpu && !s.RequiresGpu && s.RequiredRamBytes == ElectionMemory && s.ResourceSafetyFactor == .8m, _ct));
                Require((await FinancialStateAsync(db)).Reserved == initial && initial >= accelerated && accelerated >= final);
                Require(await service.AcceptSubtaskAsync(original, gpu.ProviderId, gpu.Id, _ct) == null);

                // Only upload changes. The 96-byte send alone could not overturn the NPU's
                // lead. The authorized 1 MiB return has to be included again at claim time.
                Require(await registry.UpdateCapacityAsync(npu, new(4 * GiB, 0, 32 * GiB, 200, 10, 1), _ct));
                Require(await service.AcceptSubtaskAsync(original, npu.ProviderId, npu.Id, _ct) == null);
                Require(await service.AcceptSubtaskAsync(original, cpu.ProviderId, cpu.Id, _ct) == null);
                var minimum = (long)decimal.Ceiling(ElectionMemory / .8m);
                AvailableCapacityDto GpuCapacity(long loss) => new(
                    unified ? 2 * minimum - loss : 4 * GiB, unified ? minimum : minimum - loss, 32 * GiB, 200, 100, 1);
                // Check the boundary before a first lease, independently of any retry exclusion.
                Require(await registry.UpdateCapacityAsync(gpu, GpuCapacity(1), _ct));
                Require(await service.AcceptSubtaskAsync(original, gpu.ProviderId, gpu.Id, _ct) == null);
                Require((await FinancialStateAsync(db)).Reserved == initial);
                Require(await registry.UpdateCapacityAsync(gpu, GpuCapacity(0), _ct));
                var granted = Present(await service.AcceptSubtaskAsync(original, gpu.ProviderId, gpu.Id, _ct));
                var lease = Lease(granted);
                Require(granted.Subtask.RequiresGpu && !granted.Subtask.RequiresNpu &&
                    granted.Subtask.RequiredVideoMemoryBytes == ElectionMemory && (await FinancialStateAsync(db)).Reserved == accelerated);
                Require(await service.UpdateProgressAsync(lease, 5, _ct) != null);

                // A failed worker stops heartbeats. Do not equate occupied memory with a
                // revocation until the old lease has expired and the worker reports again.
                Advance(_limits.LeaseSeconds + 1);
                var retry = (await service.RecoverExpiredAsync(_ct)).Single();
                Require(retry.WasReassigned && retry.Subtask.TaskId == task && retry.Subtask.Id != original);
                Advance(_limits.SweepSeconds + 1);
                Require(await registry.UpdateCapacityAsync(gpu, GpuCapacity(1), _ct));
                Require(await registry.UpdateCapacityAsync(cpu, new(10 * GiB, 0, 32 * GiB, 200, 100, 1), _ct));
                // Restore the fastest public link. Its NPU now exceeds the accepted GPU
                // reservation. Private runs are free, so keep the slow link for that case.
                Require(await registry.UpdateCapacityAsync(npu, new(4 * GiB, 0, 32 * GiB, 200, run.Personal ? 10 : 100, 1), _ct));
                var replacement = retry.Subtask.Id;
                Require(await service.AcceptSubtaskAsync(replacement, npu.ProviderId, npu.Id, _ct) == null);
                Require(await service.AcceptSubtaskAsync(replacement, gpu.ProviderId, gpu.Id, _ct) == null);
                Require((await FinancialStateAsync(db)).Reserved == accelerated);
                var restored = Present(await service.AcceptSubtaskAsync(replacement, cpu.ProviderId, cpu.Id, _ct));
                var resumed = Lease(restored);
                var dto = SubtaskMapping.CreateDto(restored.Subtask);
                Require(dto.ExecutionSpec?.KernelProfile?.CpuOnly == true && dto.ExecutionSpec.RegionReuse?.SourceSubtaskId == original &&
                    !dto.ResourceRequirements.RequiresGpu && !dto.ResourceRequirements.RequiresNpu &&
                    dto.ResourceRequirements.VideoMemoryBytes == 0 && (await FinancialStateAsync(db)).Reserved == final);
                Advance(2);
                SubmitResultDto Report(WorkerLease grant, string processor)
                {
                    var file = ArtifactReference.Create(task, grant.SubtaskId, TaskUploadFileType.Output, "y", "npy");
                    return Result(grant, 1, processor, .01, new[] { TensorFileResult.Create("y", file, new string('b', 64), "Binary", "npy") });
                }
                Require(await service.CompleteSubtaskAsync(lease, Report(lease, "gpu"), _ct) == null);
                var report = Report(resumed, "cpu");
                Require(Present(await service.CompleteSubtaskAsync(resumed, report, _ct)).TaskCompleted);
                Require(Present(await service.CompleteSubtaskAsync(resumed, report, _ct)).Replay);
                var settled = await SettlementForRun(db, Requester, task, _ct);
                Require(settled.Maximum == final && settled.Charge == settled.Debited && settled.Debited <= final &&
                    settled.Debits == (target == RunTarget.Network ? 1 : 0) && settled.Credits == settled.Debits &&
                    (target == RunTarget.Network ? settled.Debited > 0 && settled.Paid > 0 : settled.Debited == 0));
                Require(await RegionStore.Find(db, Requester, target, Guid.Parse(quote.QuoteId), _ct) is
                    { Sequence: 1, RemainingOperations: 0, RemainingBytes: 0, ReservedUsd: 0 });
                Require((await FinancialStateAsync(db)).Reserved == 0);
                Console.WriteLine($"PASS three simultaneous simulated {target} offers, NPU upload 100 to 10 Mbps, " +
                    $"GPU {(unified ? "shared RAM" : "dedicated VRAM")} boundary minus 1 byte, CPU retry, {settled.Debits} debit.");
            }
            finally
            {
                foreach (var device in devices) LiveWorkers.Remove(device);
            }
        }
    }
}
