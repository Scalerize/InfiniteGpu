using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using InfiniteGPU.Backend.Features.Artifacts.Domain;
using InfiniteGPU.Backend.Features.Pricing.Domain;
using InfiniteGPU.Backend.Features.Subtasks;
using InfiniteGPU.Backend.Features.Tasks.Application;
using RegionTask = InfiniteGPU.Backend.Features.Tasks.Endpoints.TaskEndpoints.CreateTaskRequest;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private static HardwareCapabilitiesDto PortablePhone() => ProfiledHardware() with
    {
        SupportsLanguage = false, LanguageMemoryBytes = 0, LanguageCacheBytes = 0, DirectRegions = true,
        Engines = new(WorkerEngineProfileDto.Revision)
        {
            PortableRegions = true, AcceleratorsAllowed = false, UnifiedMemory = true,
            Limits = new(16 * GiB, 0, 128 * GiB, null)
        }
    };

    private async Task CheckPortableRegionAsync(AppDbContext db, TaskAssignmentService service,
        HttpClient http, string token)
    {
        var hardware = PortablePhone();
        var phone = await ConnectAsync(db, "portable-cpu", Provider, hardware);
        LiveWorkers.Register(phone);
        try
        {
            var ordinary = await OneAsync(db);
            Require(await service.AcceptSubtaskAsync(ordinary.Id, Provider, phone.Id, _ct) == null);
            // This negative fixture is a real, dispatchable desktop job. Do not leave it
            // competing for the only slot in later whole-queue election scenarios.
            Require(await service.CancelTaskAsync(ordinary.TaskId, Requester, _ct));
            var limits = new RegionQuoteRequest(1, 128, 300, new string('d', 64));
            using var offer = await HostRequestAsync(http, "/api/tasks/region-quote", token, limits);
            Require(offer.IsSuccessStatusCode);
            var quote = Present(await offer.Content.ReadFromJsonAsync<RegionQuoteDto>(_ct));
            var hint = RegionHint() with { Steps = 2, Float32Only = false, PortableProfile = WorkerEngineProfileDto.PortableRegionProfile };
            Require((hint with { Operations = 2L * 384 * 384 * 384, TensorBytes = 3L * 384 * 384 * sizeof(float), Steps = 1 })
                .FitsPortableRegion());
            Require((hint with { Operations = 128_000_000 }).FitsPortableRegion());
            var managed = NewRegion() with { Resources = new() { KernelProfile = KernelProfileDto.ManagedRegion } };
            var request = new RegionSubmission<RegionTask>(quote.QuoteId, 1, 32, managed, hint);
            var signal = await OpenDirectRegionAsync(db, Guid.Parse(quote.QuoteId), request.Task.TaskId);
            foreach (var invalid in new[] { hint with { Steps = 129 }, hint with { Steps = 0 },
                         hint with { Operations = 0 }, hint with { TensorBytes = 0 },
                         hint with { TensorBytes = (32L << 20) + 1 }, hint with { Operations = 128_000_001 },
                         hint with { PortableProfile = "unsupported" } })
            {
                using var bad = await HostRequestAsync(http, "/api/tasks/region", token, request with { Workload = invalid });
                Require(bad.StatusCode == HttpStatusCode.UnprocessableEntity);
            }
            using var missing = await HostRequestAsync(http, "/api/tasks/region", token,
                request with { Workload = hint with { PortableProfile = null } });
            Require(missing.StatusCode == HttpStatusCode.Conflict && (await FinancialStateAsync(db)).Reserved == 0);
            using var created = await HostRequestAsync(http, "/api/tasks/region", token, request);
            Require(created.StatusCode == HttpStatusCode.Created, $"Portable CPU region returned {created.StatusCode}");
            var work = request.Task.InitialSubtaskId!.Value;
            var desktop = await ConnectAsync(db, "ordinary-cpu", Provider, Hardware());
            Require(await service.AcceptSubtaskAsync(work, Provider, desktop.Id, _ct) == null);
            var grant = Present(await service.AcceptSubtaskAsync(work, Provider, phone.Id, _ct));
            var assignment = SubtaskMapping.CreateDto(grant.Subtask);
            Require(assignment.ExecutionSpec is { PortableProfile: WorkerEngineProfileDto.PortableRegionProfile,
                KernelProfile: null } && !assignment.ResourceRequirements.ReservesAccelerator());
            var lease = Lease(grant);
            await CheckDirectRegionAsync(service, signal, phone, request.Task.TaskId, lease);
            Advance(2);
            var file = ArtifactReference.Create(request.Task.TaskId, work, TaskUploadFileType.Output, "y", "npy");
            var outputs = new[] { TensorFileResult.Create("y", file, new string('b', 64), "Binary", "npy") };
            Require(Present(await service.CompleteSubtaskAsync(lease, Result(lease, 1, "cpu", .01, outputs), _ct)).TaskCompleted);
            Require(await signal.Completed.WaitAsync(db, Requester, "sender", request.Task.TaskId, _ct) == null);
            Console.WriteLine("PASS direct answer revoked on disconnect, consent withdrawal, suspend and lease completion.");
            await CheckPortableReceiptAsync(db, http, token, request.Task.TaskId, work, "cpu");
            Require((await FinancialStateAsync(db)).Reserved == 0);
            Console.WriteLine("PASS portable typed region, bounded workload, dedicated CPU grant, blocked ordinary ONNX.");
        }
        finally { LiveWorkers.Remove(phone); }

        foreach (var (gpu, npu) in new[] { (true, false), (false, true), (true, true) })
            await CheckPhoneGrantAsync(db, service, http, token, hardware, gpu, npu);
    }

    private HardwareCapabilitiesDto AcceleratedPhone(HardwareCapabilitiesDto cpu, bool gpu, bool npu)
    {
        long shared = gpu ? 64L << 20 : 0;
        var profile = Present(cpu.Engines) with
        {
            AcceleratorsAllowed = true, GpuVerified = gpu, Limits = new(8 * GiB, shared, 8 * GiB, null)
        };
        return cpu with
        {
            Engines = profile, AutomaticOnnx = true, DirectRegions = true, ExecutionProvider = gpu ? "gpu" : "npu",
            TotalVideoMemoryBytes = shared, AvailableVideoMemoryBytes = shared, CpuEstimatedTops = .02,
            GpuName = gpu ? "Test GPU" : null, GpuEstimatedTops = gpu ? .05 : null,
            NpuName = npu ? "Test NPU" : null, NpuVerified = npu, NpuEstimatedTops = npu ? .09 : null,
            Measurements = new()
            {
                MetricsVersion = 2, Timestamp = database.Clock.GetUtcNow(), CalibratedAt = database.Clock.GetUtcNow(),
                CpuGflops = 20, GpuName = gpu ? "Test GPU" : null, GpuGflops = gpu ? 50 : null,
                NpuName = npu ? "Test NPU" : null, NpuGflops = npu ? 90 : null, NpuVerified = npu
            }
        };
    }

    private async Task CheckPhoneGrantAsync(AppDbContext db, TaskAssignmentService service, HttpClient http,
        string token, HardwareCapabilitiesDto cpu, bool gpu, bool npu)
    {
        var hardware = AcceleratedPhone(cpu, gpu, npu);
        long shared = hardware.TotalVideoMemoryBytes;
        var profile = Present(hardware.Engines);
        foreach (var bad in new[]
        {
            hardware with { Engines = profile with { AcceleratorsAllowed = false } },
            hardware with { Measurements = null }, hardware with { AutomaticOnnx = false },
            hardware with { Engines = profile with { UnifiedMemory = false } },
            Hardware() with { DirectRegions = true }
        })
            Require(await database.Registry(db).JoinAsync(Provider, "invalid", "invalid", bad, _ct) == null);
        var limits = new RegionQuoteRequest(1, 128, 300, new string('d', 64));
        using var offer = await HostRequestAsync(http, "/api/tasks/region-quote", token, limits);
        var quote = Present(await offer.Content.ReadFromJsonAsync<RegionQuoteDto>(_ct));
        var hint = RegionHint() with { Steps = 2, Float32Only = gpu, PortableProfile = WorkerEngineProfileDto.PortableRegionProfile };
        var request = new RegionSubmission<RegionTask>(quote.QuoteId, 1, 32, NewRegion(), hint);
        string name = $"android-{gpu}-{npu}";
        var limited = await ConnectAsync(db, name, Provider, hardware with { MinimumGrossHourly = 1000 });
        LiveWorkers.Register(limited);
        try
        {
            using var refused = await HostRequestAsync(http, "/api/tasks/region", token, request);
            Require(refused.StatusCode == HttpStatusCode.Conflict && (await FinancialStateAsync(db)).Reserved == 0);
        }
        finally { LiveWorkers.Remove(limited); }
        var phone = await ConnectAsync(db, name, Provider, hardware);
        LiveWorkers.Register(phone);
        try
        {
            using var created = await HostRequestAsync(http, "/api/tasks/region", token, request);
            Require(created.StatusCode == HttpStatusCode.Created, $"Phone region creation returned {created.StatusCode}");
            var work = request.Task.InitialSubtaskId!.Value;
            var grant = Present(await service.AcceptSubtaskAsync(work, Provider, phone.Id, _ct));
            var dto = SubtaskMapping.CreateDto(grant.Subtask);
            Require(dto.ExecutionState?.AutomaticOnnx == new AutomaticOnnxDto(gpu, npu) &&
                dto.ExecutionSpec?.PortableProfile == WorkerEngineProfileDto.PortableRegionProfile &&
                !dto.ResourceRequirements.ReservesAccelerator(), $"Invalid automatic grant GPU={gpu} NPU={npu}");
            var lease = Lease(grant);
            Require(await service.UpdateProgressAsync(lease, 5, _ct) != null);
            Advance(2);
            var file = ArtifactReference.Create(request.Task.TaskId, work, TaskUploadFileType.Output, "y", "npy");
            SubmitResultDto Report(string device, long bytes, bool unified = true) => new()
            {
                SubtaskId = lease.SubtaskId, LeaseId = lease.LeaseId, CompletedAtUtc = database.Clock.GetUtcNow(),
                Metrics = new() { Device = device, DurationSeconds = 1, AcceleratorBytes = bytes, SharedMemory = unified },
                Outputs = new[] { TensorFileResult.Create("y", file, new string('b', 64), "Binary", "npy") }
            };
            Require(await service.CompleteSubtaskAsync(lease, Report("gpu", shared + 1), _ct) == null);
            if (!npu) Require(await service.CompleteSubtaskAsync(lease, Report("npu", 32), _ct) == null);
            Require(await service.CompleteSubtaskAsync(lease, Report("cpu", 32), _ct) == null);
            Require(await service.CompleteSubtaskAsync(lease, Report(npu ? "npu" : "gpu", 32, false), _ct) == null);
            Require(await service.CompleteSubtaskAsync(lease,
                Report(npu ? "npu" : "gpu", WorkerEngineProfileDto.PortableTensorBytes + 1), _ct) == null);
            Require(Present(await service.CompleteSubtaskAsync(lease, Report(npu ? "npu" : "gpu", 32), _ct)).TaskCompleted);
            await CheckPortableReceiptAsync(db, http, token, request.Task.TaskId, work, npu ? "npu" : "gpu");
            Require((await FinancialStateAsync(db)).Reserved == 0);
            Console.WriteLine($"PASS Android GPU={gpu} NPU={npu}, consent, optional grant, CPU rate and engine receipt.");
        }
        finally { LiveWorkers.Remove(phone); }
    }

    private async Task CheckPortableReceiptAsync(AppDbContext db, HttpClient http, string token, Guid task, Guid work,
        string engine, bool owned = false, string? phase = null)
    {
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };
        using var response = await HostRequestAsync(http, $"/api/tasks/{task:D}/receipt", token);
        Require(response.IsSuccessStatusCode);
        var receipt = Present(await response.Content.ReadFromJsonAsync<TaskReceiptDto>(json, _ct));
        var settled = await SettlementForRun(db, Requester, task, _ct);
        var line = receipt.Lines.Single();
        Require(receipt.TaskId == task && receipt.Status == TaskState.Completed && !receipt.Synthetic &&
            receipt is { Profile: "cpu", Unit: "item", ItemCount: 1, TransfersBilled: false, ReservedUsd: "0" } &&
            receipt.MaximumUsd == FrozenPrice.Usd(settled.Maximum) && receipt.ChargedUsd == FrozenPrice.Usd(settled.Debited) &&
            line.PortableProfile == WorkerEngineProfileDto.PortableRegionProfile && line.Engine == engine &&
                line.RegionPhase == phase &&
            line.SubtaskId == work && line.Phase == "inference" && line.OwnDevice == owned && line.ChargedUsd == receipt.ChargedUsd);
        if (owned)
            Require(settled is { Debited: 0, Debits: 0, Credits: 0 } && receipt.ChargedUsd == FrozenPrice.Usd(0m));
    }
}
