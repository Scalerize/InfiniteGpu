using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Backend.Features.Pricing.Domain;
using InfiniteGPU.Backend.Features.Templates.Domain;
using InfiniteGPU.Desktop.Services;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private static readonly PipelineGuidance PairProfile =
        new(1, 1, 2, 0, 2, 16, 5, 16, 16, false, false, 8, 32, 5);

    private static readonly ActivationFile GuidedOutput = new("not read", 4096, new string('A', 64));

    private static HardwareCapabilitiesDto GuidanceHardware(bool direct = true) =>
        Hardware(protocol: HardwareCapabilitiesDto.ComponentProtocol, language: true) with
        {
            SupportsPipelines = true, PipelineRuntime = PipelineBundle.Runtime, DirectActivations = direct
        };

    private static PipelineParameters ReadGuided(string parameters) =>
        Present(JsonSerializer.Deserialize<PipelineParameters>(parameters, JsonSerializerOptions.Web));

    internal async Task GuidanceAsync()
    {
        await GuidanceSchedulesAsync();
        await SeedAsync();
        foreach (var target in new[] { RunTarget.Personal, RunTarget.Network, RunTarget.Mixed })
            await GuidanceDispatchAsync(target);
        await GuidanceIntervalsAsync();
        await GuidanceRecoveryAsync();
        await GuidanceReservationPagesAsync();
        await GuidanceHandoffAsync();
    }

    private async Task<(Subtask Job, WorkerLease Leader)> StartGuidanceAsync(AppDbContext db,
        TaskAssignmentService service, WorkerConnection worker, RunTarget target, bool required)
    {
        var job = await ActivationPlanAsync(db, 3, personal: target == RunTarget.Personal,
            guidance: PairProfile with { Required = required }, mixed: target == RunTarget.Mixed);
        var first = await AcceptAsync(service, job, worker);
        Advance(3);
        var activation = ActivationReport(job.TaskId, job.Id, first.LeaseId, [GuidedOutput]);
        Require((await service.OfferActivationsAsync(first, activation, _ct)).Count == 0);
        Require(await service.CompleteSubtaskAsync(first, activation, _ct) is { TaskCompleted: false });
        var next = await db.Subtasks.AsNoTracking().SingleAsync(s => s.TaskId == job.TaskId &&
            s.Status == SubtaskStatus.Pending, _ct);
        Require(next.ExecutionSpecJson.StartsWith(PipelineSpec.GuidancePrefix, StringComparison.Ordinal) == required);
        if (required)
        {
            // A V5 worker with the right role and capacity must still be
            // excluded before TOP if direct predictions are disabled.
            LiveWorkers.Register(worker with { Capabilities = GuidanceHardware(false) });
            try
            {
                database.Sql.Reset();
                var candidates = await DispatchQueries.Candidates(db, [worker.Id], next.Id,
                    "", Now, 1, 1, 0, null, false, null).ToArrayAsync(_ct);
                Require(candidates.Length == 0 && database.Sql.Statements.Length == 1);
            }
            finally { LiveWorkers.Register(worker); }
        }
        var leader = await AcceptAsync(service, next, worker);
        Advance(3);
        return (next, leader);
    }

    private async Task GuidanceDispatchAsync(RunTarget target)
    {
        await using var db = database.Open();
        var verifier = new Verifier { Available = true };
        var service = database.Service(db, artifacts: verifier);
        string first = target == RunTarget.Network ? Provider : Requester;
        string second = target == RunTarget.Personal ? Requester : Other;
        var a = await ConnectAsync(db, $"guided-a-{target}", first, GuidanceHardware());
        var b = await ConnectAsync(db, $"guided-b-{target}", second, GuidanceHardware());
        LiveWorkers.Register(a);
        try
        {
            var (job, leader) = await StartGuidanceAsync(db, service, a, target, required: true);
            var report = ActivationReport(job.TaskId, job.Id, leader.LeaseId, [GuidedOutput]);
            Require(await service.ReserveGuidanceAsync(leader, _ct) == null);
            Require(await service.CompleteSubtaskAsync(leader, report, _ct) == null);
            foreach (var incapable in new[] { ActivationHardware(), GuidanceHardware(false) })
            {
                LiveWorkers.Register(b with { Capabilities = incapable });
                Require(await service.ReserveGuidanceAsync(leader, _ct) == null);
            }
            Require((await TestQueries.State(db, job.Id, _ct)) is { LiveLeases: 1, Debits: 0, Earnings: 0 });
            LiveWorkers.Register(b);
            LiveWorkers.Register(a with { Capabilities = GuidanceHardware(false) });
            Require(await service.ReserveGuidanceAsync(leader, _ct) == null);
            LiveWorkers.Register(a);
            Require(await service.ReserveGuidanceAsync(leader with { ConnectionId = "old" }, _ct) == null);
            if (target == RunTarget.Network)
            {
                var busy = await AcceptAsync(service, await OneAsync(db), b);
                Advance(3);
                Require(await service.ReserveGuidanceAsync(leader, _ct) == null);
                Require(!await db.Subtasks.AsNoTracking().AnyAsync(s => s.PendingActivationId == job.Id, _ct));
                var unreserved = await db.Subtasks.AsNoTracking().SingleAsync(s => s.Id == job.Id, _ct);
                Require(unreserved.Params == job.Params);
                Require(Present(await service.CompleteSubtaskAsync(busy, Result(busy, 1), _ct)).TaskCompleted);
            }
            var pair = Present(await service.ReserveGuidanceAsync(leader, _ct));
            var helper = Lease(pair.Grant);
            Require(helper.DeviceId == b.Id && leader.DeviceId == a.Id && a.Id != b.Id);
            var delegated = ReadGuided(pair.Grant.Subtask.Params);
            Require(delegated.GuidanceSeat == new GuidanceSeat(GuidanceSeat.Session(pair.Receipt), true) &&
                delegated.Inputs.Count == 0 && delegated.Pipeline.Inputs.Length == 0 &&
                delegated.Pipeline.Limits?.DiffusionSeed == null && delegated.Partition is { Input: null, Index: 1 });
            Require(await service.ReserveGuidanceAsync(leader, _ct) == null);
            Require(await service.CompleteSubtaskAsync(leader, report, _ct) == null);
            Advance(3);
            var proof = new GuidanceReceiptDto(helper.SubtaskId, helper.LeaseId, job.Id, pair.Receipt, report.Metrics);
            Require(!await service.ConfirmGuidanceAsync(leader, proof, _ct));
            Require(!await service.ConfirmGuidanceAsync(helper, proof with { Receipt = Guid.NewGuid() }, _ct));
            Require(!await service.ConfirmGuidanceAsync(helper, proof with { Receipt = Guid.Empty }, _ct));
            Require((await TestQueries.State(db, helper.SubtaskId, _ct)).LiveLeases == 1);
            Require(!await service.ConfirmGuidanceAsync(helper, proof with { SourceId = Guid.NewGuid() }, _ct));
            Require(!await service.ConfirmGuidanceAsync(helper, proof with { LeaseId = Guid.NewGuid() }, _ct));
            Require(!await service.ConfirmGuidanceAsync(helper, proof with
            {
                Metrics = new() { Device = "cpu", ComputeSeconds = 1, DurationSeconds = 1, WorkingBytes = GiB * 2 }
            }, _ct));
            foreach (var pc in new[] { a, b })
            {
                LiveWorkers.Register(pc with { Capabilities = GuidanceHardware(false) });
                try { Require(!await service.ConfirmGuidanceAsync(helper, proof, _ct)); }
                finally { LiveWorkers.Register(pc); }
            }
            await CheckCapacityAsync(busy: true);
            Require(await service.UpdateProgressAsync(helper, 99, _ct) != null);
            Require(await service.ConfirmGuidanceAsync(helper, proof, _ct));
            Require(await service.UpdateProgressAsync(helper, 99, _ct) == null);
            Require(!await service.ConfirmGuidanceAsync(helper, proof, _ct));
            Require((await TestQueries.State(db, helper.SubtaskId, _ct)) is
                { Status: SubtaskStatus.Executing, LiveLeases: 0, Earnings: 0, Debits: 0 });
            await CheckCapacityAsync(busy: false);
            if (target == RunTarget.Network)
            {
                var otherJob = await AcceptAsync(service, await OneAsync(db), b);
                Advance(3);
                Require(Present(await service.CompleteSubtaskAsync(otherJob, Result(otherJob, 1), _ct)).TaskCompleted);
                Require(!await service.ConfirmGuidanceAsync(helper, proof, _ct));
            }
            Require((await service.OfferActivationsAsync(leader, report, _ct)).Count == 0);
            verifier.Available = false;
            Require(await service.CompleteSubtaskAsync(leader, report, _ct) == null);
            Require((await TestQueries.State(db, helper.SubtaskId, _ct)).Status == SubtaskStatus.Executing);
            verifier.Available = true;
            Require(await service.CompleteSubtaskAsync(leader, report, _ct) is { TaskCompleted: false });
            Require((await TestQueries.State(db, helper.SubtaskId, _ct)).Status == SubtaskStatus.Completed);
            var meters = await db.Subtasks.AsNoTracking().Where(s => s.TaskId == job.TaskId &&
                s.ExecutionStageId == job.ExecutionStageId).Select(s => s.MeterJson).ToArrayAsync(_ct);
            Require(meters.Length == 2 && meters.All(m =>
                JsonSerializer.Deserialize<Meter>(Present(m)) is { Phase: "pipeline-stage", Effort: 256m }));
            var terminal = await db.Subtasks.AsNoTracking().SingleAsync(s => s.TaskId == job.TaskId &&
                s.Status == SubtaskStatus.Pending, _ct);
            Require(ReadGuided(terminal.Params).GuidanceSeat == null &&
                !terminal.ExecutionSpecJson.StartsWith(PipelineSpec.GuidancePrefix, StringComparison.Ordinal));
            var last = await AcceptAsync(service, terminal, a);
            Advance(3);
            Require(await service.CompleteSubtaskAsync(last, LastReport(terminal.Id, last.LeaseId), _ct)
                is { TaskCompleted: true });
            var price = await db.Tasks.AsNoTracking().Where(t => t.Id == job.TaskId)
                .Select(t => new { t.PricingJson, t.ChargedUsd }).SingleAsync(_ct);
            var maximum = FrozenPrice.Restore(Present(price.PricingJson)).Maximum;
            Require(price.ChargedUsd is >= 0 && price.ChargedUsd <= maximum &&
                (price.ChargedUsd == 0) == (target == RunTarget.Personal));
            Console.WriteLine($"PASS guidance {target}, independent direct leases, durable result, single-use receipts.");

            async Task CheckCapacityAsync(bool busy)
            {
                var devices = await ProviderListings.Devices(db, second, null, null, 128, Now.Date, Now).ToArrayAsync(_ct);
                Require(devices.Single(d => d.Id == b.Id).Busy == busy);
                var policy = new WorkerOffers.Request(WorkerOffers.Engine.ComponentPipeline, Requester, target, 1m, Model);
                var offers = await WorkerOffers.ReadAsync(db, Now.AddMinutes(-1), [], policy, _ct, [b.Id])
                    .ToArrayAsync(_ct);
                Require(offers.Any(o => o.Id == b.Id) != busy);
            }
        }
        finally
        {
            LiveWorkers.Remove(a);
            LiveWorkers.Remove(b);
        }
    }

    private async Task GuidanceRecoveryAsync()
    {
        await using var db = database.Open();
        var service = database.Service(db, artifacts: new Verifier { Available = true });
        var a = await ConnectAsync(db, "retry-leader", Provider, GuidanceHardware());
        var b = await ConnectAsync(db, "retry-helper", Other, GuidanceHardware());
        LiveWorkers.Register(a);
        LiveWorkers.Register(b);
        try
        {
            foreach (var mode in new[] { "leader", "helper", "both-expired", "confirmed", "required",
                "cancel", "confirmed-cancel", "helper-expired", "leader-expired" })
            {
                bool required = mode == "required";
                var (job, leader) = await StartGuidanceAsync(db, service, a, RunTarget.Network, required);
                var pair = Present(await service.ReserveGuidanceAsync(leader, _ct));
                var helper = Lease(pair.Grant);
                Advance(3);
                var receipt = new GuidanceReceiptDto(helper.SubtaskId, helper.LeaseId, job.Id, pair.Receipt,
                    ActivationReport(job.TaskId, job.Id, leader.LeaseId, [GuidedOutput]).Metrics);
                if (mode == "helper") Require(await service.FailSubtaskAsync(helper, _ct) != null);
                if (mode is "confirmed" or "confirmed-cancel")
                    Require(await service.ConfirmGuidanceAsync(helper, receipt, _ct));
                if (mode is "cancel" or "confirmed-cancel")
                {
                    Require(await service.CancelTaskAsync(job.TaskId, Requester, _ct));
                    Require(!await service.ConfirmGuidanceAsync(helper, receipt, _ct));
                    foreach (var id in new[] { helper.SubtaskId, job.Id })
                        Require((await TestQueries.State(db, id, _ct)) is
                            { LiveLeases: 0, Status: SubtaskStatus.Failed, Earnings: 0, Debits: 0 });
                    continue;
                }
                if (mode is "helper-expired" or "leader-expired")
                {
                    int half = _limits.LeaseSeconds / 2;
                    Advance(half);
                    var survivor = mode == "helper-expired" ? leader : helper;
                    Require(await service.UpdateProgressAsync(survivor, 99, _ct) != null);
                    Advance(_limits.LeaseSeconds - half + 1);
                    Require(!await service.ConfirmGuidanceAsync(helper, receipt, _ct));
                    if (mode == "helper-expired")
                    {
                        Require((await service.RecoverExpiredAsync(_ct)).Count == 0);
                        Require((await TestQueries.State(db, job.Id, _ct)).LiveLeases == 1);
                    }
                }
                if (mode == "both-expired") Advance(_limits.LeaseSeconds + 1);
                var failure = mode is "both-expired" or "leader-expired"
                    ? (await service.RecoverExpiredAsync(_ct)).Single()
                    : Present(await service.FailSubtaskAsync(leader, _ct));
                var replay = ReadGuided(failure.Subtask.Params);
                Require(failure.WasReassigned && replay.GuidanceSeat == null &&
                    replay.Partition is { Index: 1, Input: not null } replayPlan &&
                    (replayPlan.Stages[1].Guidance != null) == required);
                Require(!await service.ConfirmGuidanceAsync(helper, receipt, _ct));
                Require(!await db.Subtasks.AsNoTracking().AnyAsync(s => s.PendingActivationId == job.Id, _ct));
                Require((await TestQueries.State(db, failure.Subtask.Id, _ct)) is
                    { LiveLeases: 0, Earnings: 0, Debits: 0 });
                Require(await service.CancelTaskAsync(job.TaskId, Requester, _ct));
            }
            Console.WriteLine("PASS guidance retries, strict reservation, serial fallback, cancellation and no orphan charges.");
        }
        finally
        {
            LiveWorkers.Remove(a);
            LiveWorkers.Remove(b);
        }
    }
}
