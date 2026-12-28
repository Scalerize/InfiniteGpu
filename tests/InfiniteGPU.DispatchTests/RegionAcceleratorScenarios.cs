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
    private async Task CheckRegionAcceleratorsAsync(AppDbContext db, TaskAssignmentService service,
        HttpClient http, string token, string other)
    {
        var card = new RateCard { GpuMultiplier = 2m, NpuMultiplier = 3m };
        var dual = Hardware(tops: .1, execution: "gpu") with
        {
            GpuName = "Test GPU", GpuEstimatedTops = 8, NpuName = "Test NPU", NpuVerified = true, NpuEstimatedTops = 50
        };
        var local = await ConnectAsync(db, "region-dual-local", Requester, dual with { PersonalOnly = true });
        var paid = await ConnectAsync(db, "region-dual-paid", Provider, dual);
        foreach (var (path, target) in new[] { ("/api/tasks/", RunTarget.Network), ("/api/personal/tasks/", RunTarget.Personal),
                     ("/api/mixed/tasks/", RunTarget.Mixed) })
        {
            bool own = target == RunTarget.Personal;
            var worker = own ? local : paid;
            var cpu = await ConnectAsync(db, "region-cpu", worker.ProviderId, Hardware());
            var gpuOnly = await ConnectAsync(db, "region-gpu-only", worker.ProviderId, dual with { NpuVerified = false });
            var npuHardware = dual with
            {
                ExecutionProvider = "npu", GpuName = null, GpuEstimatedTops = null, TotalVideoMemoryBytes = 0, AvailableVideoMemoryBytes = 0,
                Engines = Present(dual.Engines) with { GpuVerified = false, Limits = new(16 * GiB, 0, 128 * GiB, null) }
            };
            var npuOnly = await ConnectAsync(db, "region-npu-only", worker.ProviderId, npuHardware);
            var unverified = await ConnectAsync(db, "region-npu-unverified", worker.ProviderId,
                Hardware() with { NpuName = "unverified", NpuEstimatedTops = 25 });
            foreach (bool gpu in new[] { true, false })
            {
                string engine = gpu ? "gpu" : "npu";
                var price = card.Compute(1, GiB, gpu ? GiB : 0, gpu, !gpu);
                var maximum = own ? 0m : price.Maximum;
                var ceiling = own ? 0m : card.Compute(1, GiB, 0, false, true).Maximum;
                await SetBalanceAsync(db, ceiling);
                var limits = new RegionQuoteRequest(1, 128, 300, new string('d', 64));
                using var offer = await HostRequestAsync(http, path + "region-quote", token, limits);
                Require(offer.IsSuccessStatusCode);
                var quote = Present(await offer.Content.ReadFromJsonAsync<RegionQuoteDto>(_ct));
                Require(quote.Target == target && quote.UnitPriceUsd == FrozenPrice.Usd(ceiling) && quote.MaximumUsd == quote.UnitPriceUsd);
                var job = NewRegion();
                var work = job.InitialSubtaskId!.Value;
                var submission = new RegionSubmission<RegionTask>(quote.QuoteId, 1, 32, job,
                    RegionHint(gpu ? 5_000_000_000L : 1_000_000_000_000L) with { TensorBytes = 4096, Steps = 2 });
                foreach (var field in new[] { "requiresGpu", "requiresNpu" })
                {
                    using var refused = await HostRequestAsync(http, path + "region", token, ForceRegionDevice(submission, field));
                    Require(refused.StatusCode == HttpStatusCode.BadRequest);
                }
                Require((await FinancialStateAsync(db)).Reserved == 0);
                LiveWorkers.Register(worker);
                using var created = await HostRequestAsync(http, path + "region", token, submission);
                LiveWorkers.Remove(worker);
                Require(created.StatusCode == HttpStatusCode.Created && (await FinancialStateAsync(db)).Reserved == maximum);
                foreach (var invalid in new[] { cpu, gpu ? npuOnly : gpuOnly, unverified })
                    Require(await service.AcceptSubtaskAsync(work, invalid.ProviderId, invalid.Id, _ct) == null,
                        $"{target} strict {engine} granted to an ineligible worker (unverified NPU: {invalid == unverified}).");
                Require(!await HasAnyGrant(db, work, _ct));
                Require(await service.AcceptSubtaskAsync(work, worker.ProviderId, worker.Id, _ct) == null,
                    "A disconnected worker cannot retain a region by its old preference.");
                LiveWorkers.Register(worker);
                Assignment grant;
                try { grant = Present(await service.AcceptSubtaskAsync(work, worker.ProviderId, worker.Id, _ct)); }
                finally { LiveWorkers.Remove(worker); }
                var assignment = SubtaskMapping.CreateDto(grant.Subtask);
                Require(assignment.ResourceRequirements.RequiresGpu == gpu && assignment.ResourceRequirements.RequiresNpu == !gpu &&
                    assignment.ExecutionSpec is { RunMode: "inference", KernelProfile.CpuOnly: false });
                Advance(2);
                var lease = Lease(grant);
                // Same current protocol, same device, but consent to accelerators is withdrawn.
                var name = own ? "region-dual-local" : "region-dual-paid";
                if (!gpu)
                {
                    foreach (double? rate in new double?[] { null, 0 })
                    {
                        var int8 = await ConnectAsync(db, name, worker.ProviderId, dual with { NpuEstimatedTops = rate });
                        Require(await service.UpdateProgressAsync(lease with { ConnectionId = int8.ConnectionId }, 5, _ct) == null,
                            "An INT8-only reconnect cannot start the FP32 NPU region.");
                    }
                }
                if (!own)
                {
                    var stopped = await ConnectAsync(db, name, worker.ProviderId, dual with { PersonalOnly = true });
                    Require(await service.UpdateProgressAsync(lease with { ConnectionId = stopped.ConnectionId }, 5, _ct) == null,
                        "A withdrawn public offer cannot start its pending region.");
                }
                var downgraded = await ConnectAsync(db, name, worker.ProviderId, Hardware());
                Require(downgraded.Id == lease.DeviceId);
                await CheckRegionLeaseDowngradeAsync(service, lease with { ConnectionId = downgraded.ConnectionId }, target, engine);
                var restored = await ConnectAsync(db, name, worker.ProviderId, Present(worker.Capabilities));
                worker = restored;
                if (own) local = restored; else paid = restored;
                lease = lease with { ConnectionId = restored.ConnectionId };
                var file = ArtifactReference.Create(job.TaskId, work, TaskUploadFileType.Output, "y", "npy");
                var output = TensorFileResult.Create("y", file, new string('b', 64), "Binary", "npy");
                SubmitResultDto Report(string device) => new()
                {
                    SubtaskId = work, LeaseId = lease.LeaseId, CompletedAtUtc = database.Clock.GetUtcNow(),
                    Metrics = new() { Device = device, ComputeSeconds = 0.5, DurationSeconds = 1, WorkingBytes = 1 << 20 },
                    Outputs = new[] { output }
                };
                Require(await service.CompleteSubtaskAsync(lease, Report("cpu"), _ct) == null);
                Require(await service.CompleteSubtaskAsync(lease, Report(gpu ? "npu" : "gpu"), _ct) == null);
                Require(await SettlementForRun(db, Requester, job.TaskId, _ct) is { Debits: 0, Credits: 0, Charge: null });
                var result = Report(engine);
                Require(Present(await service.CompleteSubtaskAsync(lease, result, _ct)).TaskCompleted);
                Require(Present(await service.CompleteSubtaskAsync(lease, result, _ct)).Replay);
                Require(await service.CompleteSubtaskAsync(lease, Report("cpu"), _ct) == null);
                var settled = await SettlementForRun(db, Requester, job.TaskId, _ct);
                Require(settled.Maximum == maximum && settled.Charge == settled.Debited && settled.Debited <= maximum &&
                    settled.Debits == (own ? 0 : 1) && settled.Credits == settled.Debits && (settled.Paid == 0) == own);
                var receiptPath = $"/api/tasks/{job.TaskId}/receipt";
                using var forbidden = await HostRequestAsync(http, receiptPath, other);
                Require(forbidden.StatusCode == HttpStatusCode.NotFound);
                using var response = await HostRequestAsync(http, receiptPath, token);
                Require(response.IsSuccessStatusCode);
                var receipt = Present(await response.Content.ReadFromJsonAsync<TaskReceiptDto>(RegionJson, _ct));
                var line = receipt.Lines.Single();
                Require(receipt.TaskId == job.TaskId && receipt.Status == TaskState.Completed && receipt.Profile == price.Profile &&
                    receipt.MaximumUsd == FrozenPrice.Usd(maximum) && receipt.ReservedUsd == "0" && receipt.ChargedUsd == FrozenPrice.Usd(settled.Debited) &&
                    line.SubtaskId == work && line.Engine == engine && line.Phase == "inference" && line.ActiveSeconds == 0.5m &&
                    line.PortableProfile == null && line.OwnDevice == own && line.ChargedUsd == receipt.ChargedUsd &&
                    line.ProviderUsd == FrozenPrice.Usd(settled.Paid));
                Require((await FinancialStateAsync(db)).Reserved == 0);
                Console.WriteLine($"PASS region {target} strict {engine}: quote, assignment, no fallback, receipt and settlement.");
            }
        }
    }

    private async Task CheckRegionLeaseDowngradeAsync(TaskAssignmentService service, WorkerLease lease,
        RunTarget target, string engine)
    {
        // The loopback host and its hosted services also write to database.Sql. Count only the
        // commands issued by this context, even when the separate renewal attempt runs.
        var trace = new SqlTrace { CaptureNextSelect = true };
        await using var db = database.Open(trace);
        Require(await DispatchQueries.Lease(db, lease.LeaseId, lease.SubtaskId, lease.DeviceId,
            lease.ProviderId, lease.ConnectionId, _ct) == null,
            $"A CPU-only reconnect retained a {target} strict {engine} lease.");
        Require(await service.UpdateProgressAsync(lease, 5, _ct) == null);
        Require(trace.Statements is [var select] && select.StartsWith("SELECT", StringComparison.Ordinal) &&
            select.Contains("FROM [ExecutionLeases]") && select.Contains("JOIN [Devices]") &&
            select.Contains("[LastConnectionId]") && select.Contains("[ProtocolVersion]") &&
            select.Contains("[ExecutionProvider]") && select.Contains("[HasGpu]") && select.Contains("[HasNpu]"));
        await trace.InspectPlanAsync($"Region {target} {engine} lease downgrade", db, _ct);
    }
}
