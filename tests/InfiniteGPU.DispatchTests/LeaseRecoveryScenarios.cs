using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using InfiniteGPU.Backend.Features.Delegation.Infrastructure;
using InfiniteGPU.Backend.Features.Subtasks;
using RegionTask = InfiniteGPU.Backend.Features.Tasks.Endpoints.TaskEndpoints.CreateTaskRequest;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    // One fault sequence shared by ordinary ONNX, exported graphs, quoted SGD and
    // delegated regions. The previous grant still exists in SQL when the same
    // device comes back with a valid V6 profile lacking the required engine.
    private async Task<Assignment> RecoverOnnxLeaseAsync(AppDbContext db, TaskAssignmentService service,
        Assignment first, WorkerConnection worker, string name, HardwareCapabilitiesDto replacement)
    {
        var before = await FinancialStateAsync(db);
        var lease = Lease(first);
        Require(lease.DeviceId == worker.Id && lease.ConnectionId == worker.ConnectionId);
        Require(await service.UpdateProgressAsync(lease, 5, _ct) != null);
        Require(await database.Registry(db).DisconnectAsync(worker, _ct));
        Require(await service.UpdateProgressAsync(lease, 10, _ct) == null);

        var reduced = await ConnectAsync(db, name, worker.ProviderId, DecoderOnly());
        Require(reduced.Id == worker.Id && reduced.ConnectionId != worker.ConnectionId);
        var stale = lease with { ConnectionId = reduced.ConnectionId };
        Require(await service.UpdateProgressAsync(stale, 20, _ct) == null);
        Require(await service.FailSubtaskAsync(stale, _ct) == null);

        Advance(_limits.LeaseSeconds + 1);
        await using var reopened = database.Open();
        var restarted = database.Service(reopened);
        var recovery = (await restarted.RecoverExpiredAsync(_ct)).Single();
        Require(recovery.WasReassigned && recovery.Subtask.TaskId == first.Subtask.TaskId);
        Require((await restarted.RecoverExpiredAsync(_ct)).Count == 0);
        var work = recovery.Subtask.Id;
        Require(await TestQueries.State(reopened, work, _ct) is
            { LiveLeases: 0, Retry: true, Status: SubtaskStatus.Pending, Earnings: 0, Debits: 0 });
        Require(await service.AcceptSubtaskAsync(work, reduced.ProviderId, reduced.Id, _ct) == null);

        Advance(_limits.SweepSeconds + 1);
        var pc = await ConnectAsync(db, name + "-replacement", worker.ProviderId, replacement);
        LiveWorkers.Register(pc);
        Assignment grant;
        try { grant = Present(await service.AcceptSubtaskAsync(work, pc.ProviderId, pc.Id, _ct)); }
        finally { LiveWorkers.Remove(pc); }
        var active = Lease(grant);
        Require(active.LeaseId != lease.LeaseId && active.DeviceId != lease.DeviceId);
        Require(await service.UpdateProgressAsync(stale, 75, _ct) == null);
        Require(await service.UpdateProgressAsync(active, 10, _ct) != null);
        var after = await FinancialStateAsync(db);
        Require(before.Reserved == after.Reserved && before.Balance == after.Balance);
        return grant;
    }

    private async Task CheckBackwardRecoveryAsync(AppDbContext db, TaskAssignmentService service,
        HttpClient http, string token, RegionQuoteRequest limits, RunTarget target, string path)
    {
        bool own = target == RunTarget.Personal;
        var name = $"backward-{target}";
        var profile = Hardware() with { PersonalOnly = own, LogicalRegionPhases = true };
        var worker = await ConnectAsync(db, name, own ? Requester : Provider, profile);
        LiveWorkers.Register(worker);
        try
        {
            var before = await FinancialStateAsync(db);
            Require(before.Reserved == 0);
            using var offer = await HostRequestAsync(http, path + "region-quote", token, limits);
            Require(offer.IsSuccessStatusCode);
            var quote = Present(await offer.Content.ReadFromJsonAsync<RegionQuoteDto>(_ct));
            Require(quote.TrainingPhases && quote.Target == target && quote.MaxCalls == 2 && quote.MaxOperations == 2);
            var id = Guid.Parse(quote.QuoteId);
            decimal total = 0;
            foreach (var phase in new[] { "forward", "backward" })
            {
                var sequence = phase == "forward" ? 1 : 2;
                var task = NewRegion();
                var input = new RegionSubmission<RegionTask>(quote.QuoteId, sequence, 32, task,
                    RegionHint() with { Phase = phase });
                using var posted = await HostRequestAsync(http, path + "region", token, input);
                Require(posted.StatusCode == HttpStatusCode.Created, $"{target} {phase} returned {posted.StatusCode}");
                var work = task.InitialSubtaskId!.Value;
                var grant = Present(await service.AcceptSubtaskAsync(work, worker.ProviderId, worker.Id, _ct));
                if (phase == "backward")
                {
                    // Forward was already paid. Losing the backward grant must neither
                    // roll back that settlement nor buy more bytes, phases or calls.
                    var lost = Lease(grant);
                    grant = await RecoverOnnxLeaseAsync(db, service, grant, worker, name, profile);
                    Require(grant.Subtask.Id != lost.SubtaskId);
                    Require(await service.CompleteSubtaskAsync(lost, PhaseReport(task.TaskId, lost, phase), _ct) == null);
                    Require(await RegionStore.Find(db, Requester, target, id, _ct) is
                        { Sequence: 2, RemainingOperations: 0, RemainingBytes: 0, ReservedUsd: 0, ClosedAtUtc: null });
                    Require((await FinancialStateAsync(db)).Balance == before.Balance - total);
                }
                var lease = Lease(grant);
                var assignment = Present(SubtaskMapping.CreateDto(grant.Subtask).ExecutionSpec);
                Require(assignment.RegionPhase == phase && assignment.RegionReuse is { } source &&
                    source.SourceSubtaskId == work && source.Scope == RegionSourceDigests.ScopeFor(id, phase));
                Advance(2);
                if (phase == "backward")
                    Require(await service.CompleteSubtaskAsync(lease, PhaseReport(task.TaskId, lease, "forward"), _ct) == null);
                var result = PhaseReport(task.TaskId, lease, phase);
                Require(await service.CompleteSubtaskAsync(lease, result, _ct) is { TaskCompleted: true, Replay: false });
                Require(await service.CompleteSubtaskAsync(lease, result, _ct) is { Replay: true });
                var settled = await SettlementForRun(db, Requester, task.TaskId, _ct);
                Require(settled.Debited == settled.Charge && settled.Debited <= settled.Maximum &&
                    settled.Debits == (own ? 0 : 1) && settled.Credits == settled.Debits && (settled.Debited == 0) == own);
                total += settled.Debited;
            }
            using var close = await HostRequestAsync(http, path + "region-close", token, new RegionCloseRequest(quote.QuoteId));
            Require(close.StatusCode == HttpStatusCode.NoContent);
            var after = await FinancialStateAsync(db);
            Require(after.Reserved == 0 && before.Balance - after.Balance == total &&
                total <= decimal.Parse(quote.MaximumUsd, CultureInfo.InvariantCulture));
            Console.WriteLine($"PASS region {target} backward timeout, forward retained, no extra quota or duplicate payment.");
        }
        finally { LiveWorkers.Remove(worker); }
    }
}
