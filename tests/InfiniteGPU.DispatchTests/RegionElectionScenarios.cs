using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using InfiniteGPU.Backend.Features.Artifacts.Domain;
using InfiniteGPU.Backend.Features.Pricing.Domain;
using InfiniteGPU.Backend.Features.Subtasks;
using InfiniteGPU.Backend.Features.Tasks.Application;
using RegionTask = InfiniteGPU.Backend.Features.Tasks.Endpoints.TaskEndpoints.CreateTaskRequest;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    // The local storage fixture reports a 64-byte model and a 32-byte input.
    private const long ElectionMemory = (512L << 20) + 2 * 64 + 3 * 32;
    private static readonly Func<AppDbContext, Guid, Guid, CancellationToken, Task<bool>> InitialGpuClaim =
        EF.CompileAsyncQuery((AppDbContext context, Guid id, Guid device, CancellationToken ct) =>
            context.Subtasks.Any(s => s.Id == id && s.PreferredDeviceId == device && s.RequiresGpu &&
                !s.RequiresNpu && s.RequiredVideoMemoryBytes == ElectionMemory));

    private async Task CheckRegionElectionAsync(AppDbContext db, TaskAssignmentService service, HttpClient http, string token)
    {
        var card = new RateCard { GpuMultiplier = 2m, NpuMultiplier = 3m };
        var baseline = Hardware(execution: "gpu", latency: 1) with
        {
            AutomaticOnnx = true, NpuName = "NPU", NpuVerified = true, NpuEstimatedTops = 50
        };
        var cpu = SampleTiming("MatMul", 4_000_000);
        HardwareCapabilitiesDto Profile(long gpu, long npu) => baseline with
        {
            Engines = Present(baseline.Engines) with
            {
                OnnxTimings = new([cpu], [SampleTiming("MatMul", gpu)], [SampleTiming("MatMul", npu)])
            }
        };
        var work = RegionHint(LargeWork) with
        {
            Arithmetic = default(Fp32Workload).Add("MatMul", LargeWork), TensorBytes = 4096
        };
        var limits = new RegionQuoteRequest(1, 128, 300, new string('a', 64));
        foreach (var (path, target) in new[] { ("/api/tasks/", RunTarget.Network), ("/api/personal/tasks/", RunTarget.Personal),
                     ("/api/mixed/tasks/", RunTarget.Mixed) })
        {
            await SetBalanceAsync(db, target == RunTarget.Personal ? 0m : 100m);
            var firstOwner = target == RunTarget.Personal ? Requester : Provider;
            var nextOwner = target == RunTarget.Network ? Other : Requester;
            var primary = await ConnectAsync(db, "election-initial-" + target, firstOwner, Profile(20_000, 0));
            LiveWorkers.Register(primary);
            WorkerConnection? next = null;
            WorkerConnection? hidden = null;
            try
            {
                using var offer = await HostRequestAsync(http, path + "region-quote", token, limits);
                Require(offer.IsSuccessStatusCode);
                var quote = Present(await offer.Content.ReadFromJsonAsync<RegionQuoteDto>(_ct));
                var submission = new RegionSubmission<RegionTask>(quote.QuoteId, 1, 32, NewRegion(), work);
                using var response = await HostRequestAsync(http, path + "region", token, submission);
                Require(response.StatusCode == HttpStatusCode.Created, $"Unexpected {target} submit {response.StatusCode}");
                var id = submission.Task.InitialSubtaskId!.Value;
                var before = target == RunTarget.Personal ? 0m :
                    card.Compute(1, ElectionMemory, ElectionMemory, true, false).Maximum;
                var receipt = await response.Content.ReadFromJsonAsync<JsonElement>(_ct);
                Require(receipt.GetProperty("estimatedCost").GetDecimal() == before &&
                    (await FinancialStateAsync(db)).Reserved == before);
                Require(await InitialGpuClaim(db, id, primary.Id, _ct));

                hidden = await ConnectAsync(db, "election-not-authorized-" + target, Other,
                    Profile(1000, 1000) with { PersonalOnly = true });
                LiveWorkers.Register(hidden);
                Require(await database.Registry(db).DisconnectAsync(primary, _ct));
                Require(await service.AcceptSubtaskAsync(id, Other, hidden.Id, _ct) == null);
                Require(await service.AcceptSubtaskAsync(id, firstOwner, primary.Id, _ct) == null);
                Require((await FinancialStateAsync(db)).Reserved == before);

                // A faster NPU fits a personal hold. On public work the higher price
                // is outside the task's reservation, even though it fits the quote.
                var refreshed = target switch
                {
                    RunTarget.Network => Profile(20_000, 10_000),
                    RunTarget.Personal => Profile(20_000, 10_000),
                    _ => Profile(20_000, 10_000) with { PersonalOnly = true }
                };
                next = await ConnectAsync(db, target == RunTarget.Personal ? "election-initial-" + target :
                    "election-refreshed-" + target, nextOwner, refreshed);
                LiveWorkers.Register(next);
                var stale = Now.AddMinutes(-_limits.MaxProfileAgeMinutes - 1);
                Require(await db.Devices.Where(d => d.Id == next.Id).ExecuteUpdateAsync(setters =>
                    setters.SetProperty(d => d.CapabilitiesMeasuredAtUtc, stale), _ct) == 1);
                Require(await service.AcceptSubtaskAsync(id, nextOwner, next.Id, _ct) == null);
                Require(await InitialGpuClaim(db, id, primary.Id, _ct) && (await FinancialStateAsync(db)).Reserved == before);
                var current = new AvailableCapacityDto(16 * GiB, target == RunTarget.Network ? 0 : 6 * GiB,
                    32 * GiB, 90, 40, 1);
                Require(await database.Registry(db).UpdateCapacityAsync(next, current, _ct));
                if (target == RunTarget.Mixed)
                {
                    // The initial public GPU has returned, but its fresh MatMul probe
                    // is slower than the owner's PC. A direct claim cannot jump the queue.
                    primary = await ConnectAsync(db, "election-initial-" + target, firstOwner, Profile(80_000, 0));
                    LiveWorkers.Register(primary);
                    Require(await service.AcceptSubtaskAsync(id, firstOwner, primary.Id, _ct) == null);
                }
                var trace = new SqlTrace();
                await using var grantContext = database.Open(trace);
                var grants = await database.Service(grantContext).ReserveConnectedAsync(_ct);
                Require(grants.Count == 1 && grants[0].Subtask.Id == id,
                    $"No {target} winner. Live {LiveWorkers.Count}, grants {grants.Count}, " +
                    $"claims {trace.Statements.Count(q => q.StartsWith("-- Dispatch.RegionClaims"))}, " +
                    $"offers {trace.Statements.Count(q => q.StartsWith("-- Dispatch.Offers"))}, " +
                    $"updates {trace.Statements.Count(q => q.StartsWith("-- Dispatch.RegionRouteSpecs"))}.");
                var grant = grants[0];
                Require(grant.Subtask.DeviceId == next.Id && grant.Subtask.AssignedProviderId == nextOwner);
                var statements = trace.Statements;
                Require(statements.Count(q => q.StartsWith("-- Dispatch.RegionClaims")) == 1 &&
                    statements.Count(q => q.StartsWith("-- Dispatch.Offers")) == 1 &&
                    statements.Count(q => q.StartsWith("-- Dispatch.RegionRouteSpecs")) == 1);
                var dto = SubtaskMapping.CreateDto(grant.Subtask);
                var gpu = target == RunTarget.Mixed;
                var npu = target == RunTarget.Personal;
                var after = npu ? 0m : card.Compute(1, ElectionMemory, gpu ? ElectionMemory : 0, gpu, false).Maximum;
                Require(dto.ResourceRequirements.RequiresGpu == gpu && dto.ResourceRequirements.RequiresNpu == npu &&
                    dto.ResourceRequirements.VideoMemoryBytes == (gpu ? ElectionMemory : 0) &&
                    dto.ExecutionSpec?.KernelProfile?.CpuOnly == (!gpu && !npu) &&
                    dto.ExecutionSpec.RegionReuse?.SourceSubtaskId == id &&
                    dto.ExecutionSpec.OnnxModelUrl == submission.Task.ModelUrl && after <= before &&
                    (await FinancialStateAsync(db)).Reserved == after);
                using var replay = await HostRequestAsync(http, path + "region", token, submission);
                Require(replay.StatusCode == HttpStatusCode.Created && (await FinancialStateAsync(db)).Reserved == after);
                var lease = Lease(grant);
                Advance(2);
                var file = ArtifactReference.Create(submission.Task.TaskId, id, TaskUploadFileType.Output, "y", "npy");
                var outputs = new[] { TensorFileResult.Create("y", file, new string('b', 64), "Binary", "npy") };
                string processor = gpu ? "gpu" : npu ? "npu" : "cpu";
                Require(await service.CompleteSubtaskAsync(lease, Result(lease, 1, npu ? "gpu" : "npu", .01, outputs), _ct) == null);
                var report = Result(lease, 1, processor, .01, outputs);
                Require(Present(await service.CompleteSubtaskAsync(lease, report, _ct)).TaskCompleted);
                Require(Present(await service.CompleteSubtaskAsync(lease, report, _ct)).Replay);
                var settled = await SettlementForRun(db, Requester, submission.Task.TaskId, _ct);
                Require(settled.Maximum == after && settled.Charge == settled.Debited && settled.Debited <= after &&
                    settled.Debits == (target == RunTarget.Network ? 1 : 0) && settled.Credits == settled.Debits);
                Require((await FinancialStateAsync(db)).Reserved == 0);
                Console.WriteLine($"PASS region election {target} GPU to {processor}, consent, expired profile, fresh capacity, family, frozen hold and one receipt.");
            }
            finally
            {
                LiveWorkers.Remove(primary);
                if (next != null) LiveWorkers.Remove(next);
                if (hidden != null) LiveWorkers.Remove(hidden);
            }
        }
    }
}
