using System.Net;
using System.Net.Http.Json;
using InfiniteGPU.Backend.Features.Artifacts.Domain;
using InfiniteGPU.Backend.Features.Pricing.Domain;
using InfiniteGPU.Backend.Features.Subtasks;
using InfiniteGPU.Backend.Features.Tasks.Application;
using RegionTask = InfiniteGPU.Backend.Features.Tasks.Endpoints.TaskEndpoints.CreateTaskRequest;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private async Task CheckPortablePhasesAsync(AppDbContext db, TaskAssignmentService service,
        HttpClient http, string token)
    {
        const string profile = WorkerEngineProfileDto.PortableRegionProfile;
        var limits = new RegionQuoteRequest(4, 512, 300, new string('8', 64)) { TrainingPhases = true };
        using var offer = await HostRequestAsync(http, "/api/tasks/region-quote", token, limits);
        Require(offer.IsSuccessStatusCode);
        var quote = Present(await offer.Content.ReadFromJsonAsync<RegionQuoteDto>(_ct));
        var hardware = AcceleratedPhone(PortablePhone(), true, true);
        var forward = RegionHint() with { Phase = "forward", PortableProfile = profile };
        var first = new RegionSubmission<RegionTask>(quote.QuoteId, 1, 32, NewRegion(), forward);

        // A valid inference probe is not a qualification for either training phase.
        var ordinary = await ConnectAsync(db, "phone-inference", Provider, hardware);
        LiveWorkers.Register(ordinary);
        try
        {
            using var refused = await HostRequestAsync(http, "/api/tasks/region", token, first);
            Require(refused.StatusCode == HttpStatusCode.Conflict && (await FinancialStateAsync(db)).Reserved == 0);
        }
        finally { LiveWorkers.Remove(ordinary); }

        var phone = await ConnectAsync(db, "phone-phases", Provider, hardware with { LogicalRegionPhases = true });
        LiveWorkers.Register(phone);
        try
        {
            int sequence = 0;
            foreach (var (phase, engine) in new[] { ("forward", "cpu"), ("backward", "gpu"),
                         ("forward", "npu"), ("backward", "cpu") })
            {
                bool managed = ++sequence == 4;
                var task = sequence == 1 ? first.Task : NewRegion();
                if (managed) task = task with { Resources = new() { KernelProfile = KernelProfileDto.ManagedRegion } };
                var hint = forward with { Phase = phase, Float32Only = !managed };
                var request = new RegionSubmission<RegionTask>(quote.QuoteId, sequence, 32, task, hint);
                using var created = await HostRequestAsync(http, "/api/tasks/region", token, request);
                Require(created.StatusCode == HttpStatusCode.Created, $"Phone {phase} returned {created.StatusCode}.");
                var work = task.InitialSubtaskId!.Value;
                var grant = Present(await service.AcceptSubtaskAsync(work, Provider, phone.Id, _ct));
                var dto = SubtaskMapping.CreateDto(grant.Subtask);
                Require(dto.ExecutionSpec is { RunMode: "inference", PortableProfile: profile, KernelProfile: null } &&
                    dto.ExecutionSpec.RegionPhase == phase && !dto.ResourceRequirements.ReservesAccelerator());
                var automatic = dto.ExecutionState?.AutomaticOnnx;
                Require(managed ? automatic == null : automatic == new AutomaticOnnxDto(true, true));
                var lease = Lease(grant);
                Require(await service.UpdateProgressAsync(lease, 5, _ct) != null);
                Advance(2);
                SubmitResultDto Report(string? reported, string device, long bytes = 0, bool shared = false) =>
                    PhaseReport(task.TaskId, lease, reported, device, bytes, shared);
                Require(await service.CompleteSubtaskAsync(lease, Report(null, "cpu"), _ct) == null);
                Require(await service.CompleteSubtaskAsync(lease,
                    Report(phase == "forward" ? "backward" : "forward", "cpu"), _ct) == null);
                Require(await service.CompleteSubtaskAsync(lease, Report(phase, "gpu", 32), _ct) == null);
                Require(await service.CompleteSubtaskAsync(lease, Report(phase, "npu", 2 << 20, true), _ct) == null);
                if (managed)
                    Require(await service.CompleteSubtaskAsync(lease, Report(phase, "gpu", 32, true), _ct) == null);
                var result = engine == "cpu" ? Report(phase, engine) : Report(phase, engine, 32, true);
                Require(Present(await service.CompleteSubtaskAsync(lease, result, _ct)).TaskCompleted);
                await CheckPortableReceiptAsync(db, http, token, task.TaskId, work, engine, phase: phase);
                Console.WriteLine($"PASS portable {phase} on {engine} with CPU price and verified output.");
            }
            Require((await FinancialStateAsync(db)).Reserved == 0);
        }
        finally { LiveWorkers.Remove(phone); }
    }
}
