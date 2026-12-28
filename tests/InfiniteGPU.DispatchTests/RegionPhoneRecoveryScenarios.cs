using System.Net;
using System.Net.Http.Json;
using InfiniteGPU.Backend.Features.Artifacts.Application;
using InfiniteGPU.Backend.Features.Artifacts.Domain;
using InfiniteGPU.Backend.Features.Delegation.Infrastructure;
using InfiniteGPU.Backend.Features.Subtasks;
using RegionTask = InfiniteGPU.Backend.Features.Tasks.Endpoints.TaskEndpoints.CreateTaskRequest;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private async Task CheckPhoneRecoveryAsync(AppDbContext db, TaskAssignmentService service,
        IProviderArtifactVerifier verifier, HttpClient http, string token,
        RegionBlobHeaders fixture, ITaskUploadUrlService urls)
    {
        const string device = "portable-recovery";
        var hardware = PortablePhone() with { DirectRegions = false };
        await SetBalanceAsync(db, 100m);
        var phone = await ConnectAsync(db, device, Provider, hardware);
        LiveWorkers.Register(phone);
        try
        {
            var limits = new RegionQuoteRequest(2, 256, 600, new string('f', 64)) { MaxOperations = 2 };
            using var offer = await HostRequestAsync(http, "/api/tasks/region-quote", token, limits);
            Require(offer.IsSuccessStatusCode);
            var quote = Present(await offer.Content.ReadFromJsonAsync<RegionQuoteDto>(_ct));
            var hint = RegionHint() with { PortableProfile = WorkerEngineProfileDto.PortableRegionProfile };
            var previous = NewRegion();
            using var seed = await HostRequestAsync(http, "/api/tasks/region", token,
                new RegionSubmission<RegionTask>(quote.QuoteId, 1, 32, previous, hint));
            Require(seed.StatusCode == HttpStatusCode.Created);
            var start = Lease(Present(await service.AcceptSubtaskAsync(previous.InitialSubtaskId!.Value,
                Provider, phone.Id, _ct)));
            Advance(2);
            var reference = ArtifactReference.Create(previous.TaskId, start.SubtaskId, TaskUploadFileType.Output, "y", "npy");
            var prior = new[] { TensorFileResult.Create("y", reference, new string('b', 64), "Binary", "npy") };
            Require(Present(await service.CompleteSubtaskAsync(start, Result(start, 1, "cpu", .01, prior), _ct)).TaskCompleted);

            var submission = new RegionSubmission<RegionTask>(quote.QuoteId, 2, 32, NewRegion(),
                hint with { Reuse = new(previous.TaskId, true, [0]) });
            using var created = await HostRequestAsync(http, "/api/tasks/region", token, submission);
            Require(created.StatusCode == HttpStatusCode.Created);
            var task = submission.Task.TaskId;
            var work = submission.Task.InitialSubtaskId!.Value;
            var first = Lease(Present(await service.AcceptSubtaskAsync(work, Provider, phone.Id, _ct)));
            Require(await service.UpdateProgressAsync(first, 5, _ct) != null);
            var reserved = (await FinancialStateAsync(db)).Reserved;
            Require(reserved > 0);

            // Drop the simulated connection without a clean disconnect or a failure notification.
            // A new server scope must recover the lease from SQL alone.
            Require(LiveWorkers.Remove(phone));
            Advance(_limits.LeaseSeconds + 1);
            await using var resumed = database.Open();
            var restarted = database.Service(resumed, artifacts: verifier);
            var recovery = (await restarted.RecoverExpiredAsync(_ct)).Single();
            var replacement = recovery.Subtask.Id;
            Require(recovery.WasReassigned && recovery.Subtask.TaskId == task && replacement != work);
            Require((await restarted.RecoverExpiredAsync(_ct)).Count == 0);
            Require(await resumed.Subtasks.IgnoreQueryFilters().AnyAsync(s => s.Id == work && s.TaskId == task &&
                s.ReplacedById == replacement && s.Status == SubtaskStatus.Failed &&
                !s.ExecutionLeases.Any(e => e.ReleasedAtUtc == null) && !s.Earnings.Any() && !s.Withdrawals.Any(), _ct));
            Require(await TestQueries.State(resumed, replacement, _ct) is
                { Status: SubtaskStatus.Pending, LiveLeases: 0, Leases: 0, Earnings: 0, Debits: 0, Retry: true });
            Require((await FinancialStateAsync(resumed)).Reserved == reserved);
            await ThrowsAsync<UnauthorizedAccessException>(() =>
                urls.GenerateReadUrlAsync(Provider, task, work, TaskUploadFileType.Model, "model", "onnx", _ct));

            Advance(_limits.SweepSeconds + 1);
            phone = await ConnectAsync(resumed, device, Provider, hardware);
            LiveWorkers.Register(phone);
            var grant = Present(await restarted.AcceptSubtaskAsync(replacement, Provider, phone.Id, _ct));
            var next = Lease(grant);
            var spec = Present(SubtaskMapping.CreateDto(grant.Subtask).ExecutionSpec);
            Require(next.DeviceId == first.DeviceId && next.ConnectionId != first.ConnectionId &&
                next.LeaseId != first.LeaseId && spec.PortableProfile == WorkerEngineProfileDto.PortableRegionProfile &&
                spec.RegionReuse?.SourceSubtaskId == work &&
                spec.RegionReuse.Scope == RegionSourceDigests.ScopeFor(Guid.Parse(quote.QuoteId)) &&
                ArtifactReference.IsFor(spec.OnnxModelUrl, task, work, TaskUploadFileType.Model, "model", "onnx"));
            Require(SubtaskMapping.CreateDto(grant.Subtask, isRequestorView: true).ExecutionSpec?.RegionReuse == null);
            await CheckRegionSourceReadsAsync(urls, fixture, submission, previous, Provider, null);
            await ThrowsAsync<UnauthorizedAccessException>(() =>
                urls.GenerateReadUrlAsync(Provider, task, replacement, TaskUploadFileType.Input, "x", "npy", _ct));
            var oldFile = ArtifactReference.Create(task, work, TaskUploadFileType.Output, "y", "npy");
            var invalid = new[] { TensorFileResult.Create("y", oldFile, new string('b', 64), "Binary", "npy") };
            var file = ArtifactReference.Create(task, replacement, TaskUploadFileType.Output, "y", "npy");
            var outputs = new[] { TensorFileResult.Create("y", file, new string('b', 64), "Binary", "npy") };
            var stale = first with { ConnectionId = next.ConnectionId };
            Require(await restarted.UpdateProgressAsync(stale, 95, _ct) == null);
            Require(await restarted.CompleteSubtaskAsync(stale, Result(stale, 1, "cpu", .01, invalid), _ct) == null);
            var crossed = next with { LeaseId = first.LeaseId };
            Require(await restarted.CompleteSubtaskAsync(crossed, Result(crossed, 1, "cpu", .01, outputs), _ct) == null);
            Require(await restarted.UpdateProgressAsync(next, 5, _ct) != null);
            Advance(2);
            Require(await restarted.CompleteSubtaskAsync(next, Result(next, 1, "cpu", .01, invalid), _ct) == null);
            var result = Result(next, 1, "cpu", .01, outputs);
            Require(Present(await restarted.CompleteSubtaskAsync(next, result, _ct)).TaskCompleted);
            Require(Present(await restarted.CompleteSubtaskAsync(next, result, _ct)).Replay);
            var settlement = await SettlementForRun(resumed, Requester, task, _ct);
            Require(settlement is { Debits: 1, Credits: 1, Debited: > 0, Paid: > 0 } &&
                settlement.Debited <= reserved && settlement.Charge == settlement.Debited);
            Require(await TestQueries.State(resumed, replacement, _ct) is
                { Status: SubtaskStatus.Completed, Leases: 1, LiveLeases: 0, Debits: 1, Earnings: 1 });
            var budget = Present(await RegionStore.Find(resumed, Requester, RunTarget.Network, Guid.Parse(quote.QuoteId), _ct));
            Require(budget is { Sequence: 2, RemainingOperations: 0, ReservedUsd: 0 });
            Require((await FinancialStateAsync(resumed)).Reserved == 0);
            await CheckPortableReceiptAsync(resumed, http, token, task, replacement, "cpu");
            Console.WriteLine("PASS Android region restart, original scoped sources, expired lease rejected, one replay, one charge and one credit.");
        }
        finally { LiveWorkers.Remove(phone); }
    }
}
