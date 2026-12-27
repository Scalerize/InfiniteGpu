using InfiniteGPU.Backend.Features.ExecutionPlans.Domain;
using InfiniteGPU.Backend.Features.Pricing.Domain;
using InfiniteGPU.Backend.Features.Pricing.Infrastructure;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private static readonly Func<AppDbContext, Guid, Guid, CancellationToken, Task<bool>> RetiredCompiler =
        EF.CompileAsyncQuery((AppDbContext db, Guid id, Guid replacement, CancellationToken ct) =>
            db.Subtasks.IgnoreQueryFilters().Any(s => s.Id == id && s.ReplacedById == replacement &&
                s.Status == SubtaskStatus.Failed && !s.Earnings.Any() && !s.Withdrawals.Any() &&
                !s.ExecutionLeases.Any(l => l.ReleasedAtUtc == null) && s.MeterJson == null));

    private async Task LegacyAcceleratorPlansAsync(AppDbContext db)
    {
        var plans = new ExecutionPlanService(db, database.Clock, dispatch: database.Options);
        var service = database.Service(db, plans: plans);
        var hardware = Hardware(protocol: 4, execution: "gpu") with { NpuVerified = true, NpuName = "NPU" };
        var legacy = await ConnectAsync(db, "rolling-v4", Other, hardware);
        var executor = await ConnectAsync(db, "rolling-gpu", Other, Hardware(protocol: 5, execution: "gpu") with
        {
            AvailableVideoMemoryBytes = 2 * GiB, NpuVerified = true, NpuName = "NPU"
        });
        var modern = await ConnectAsync(db, "rolling-v5", Provider, Hardware(protocol: 5));
        LiveWorkers.Register(legacy);
        LiveWorkers.Register(executor);
        try
        {
            foreach (string reservation in new[] { "gpu", "npu", "video" })
            {
                var job = LegacyJob();
                job.RequiresGpu = reservation == "gpu";
                job.RequiresNpu = reservation == "npu";
                job.RequiredVideoMemoryBytes = reservation == "video" ? GiB : 0;
                db.Tasks.Add(job);
                await SaveAsync(db);
                var id = job.Subtasks.Single().Id;
                Require(await service.AcceptSubtaskAsync(id, Other, legacy.Id, _ct) == null);
                var grant = Present(await service.AcceptSubtaskAsync(id, Provider, modern.Id, _ct));
                // The old PC has more VRAM. It must not enlarge the granted envelope.
                Require(grant.CompilerCapacities is { Length: 1 } capacities &&
                    (reservation != "gpu" || capacities[0].MemoryBytes <= 2 * GiB));
                Require(await service.CancelTaskAsync(job.Id, Requester, _ct));
            }

            foreach (var (acknowledged, priced) in new[] { (true, true), (false, true), (false, false) })
            {
                var job = LegacyJob();
                var compiler = job.Subtasks.Single();
                compiler.PriorAttempts = _limits.MaxAttempts - 1;
                var quote = new RateCard().Compute(1, GiB, GiB, true, false);
                if (priced)
                {
                    await RunAdmission.SaveAsync(db, job, quote, null, _ct);
                    db.ChangeTracker.Clear();
                }
                else
                {
                    db.Tasks.Add(job);
                    await SaveAsync(db);
                }
                var first = await AcceptAsync(service, compiler, legacy);
                var plan = Plan(compiler, first);
                if (acknowledged)
                    Require((await plans.SubmitAsync(Other, plan, _ct)).Status == ExecutionPlanStatus.Ready);
                // Materialize the old database state. A V4 compiler held a CPU
                // lease even when its parent reserved an accelerator.
                Require(await db.Tasks.Where(t => t.Id == job.Id)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(t => t.RequiresGpu, true), _ct) == 1);
                var lease = first;
                if (acknowledged)
                {
                    Require(await service.UpdateProgressAsync(first, 90, _ct) != null);
                    await ThrowsAsync<UnauthorizedAccessException>(() => plans.SubmitAsync(Provider, plan, _ct));
                    var changed = new ExecutionPlanSubmissionDto
                    {
                        TaskId = job.Id, CompilerSubtaskId = compiler.Id, LeaseId = first.LeaseId,
                        SourceModelSha256 = new string('b', 64), Stages = plan.Stages
                    };
                    await ThrowsAsync<ArgumentException>(() => plans.SubmitAsync(Other, changed, _ct));
                    database.Sql.Reset();
                    Require((await plans.SubmitAsync(Other, plan, _ct)).Status == ExecutionPlanStatus.Ready);
                    Require(database.Sql.Statements.Count(s => s.StartsWith("SELECT", StringComparison.Ordinal)) == 2);
                }
                else
                {
                    await ThrowsAsync<ArgumentException>(() => plans.SubmitAsync(Other, plan, _ct));
                    Require(await service.UpdateProgressAsync(first, 10, _ct) == null);
                    Require(await service.FailSubtaskAsync(first, _ct) == null);
                    Advance(_limits.LeaseSeconds + 1);
                    var recovery = (await service.RecoverExpiredAsync(_ct)).Single();
                    var next = recovery.Subtask;
                    Require(recovery.WasReassigned && !recovery.TaskFailed && next.Id != compiler.Id &&
                        next.PriorAttempts == compiler.PriorAttempts && next.Status == SubtaskStatus.Pending);
                    Require(await RetiredCompiler(db, compiler.Id, next.Id, _ct));
                    Require(PlanGraph.Metadata(next.ExecutionSpecJson).KernelProfile == KernelRuntimeDto.Current.Profile);
                    Require(await SettlementForRun(db, Requester, job.Id, _ct) is { Debits: 0, Credits: 0, Charge: null });
                    Require((await service.RecoverExpiredAsync(_ct)).Count == 0);
                    await ThrowsAsync<UnauthorizedAccessException>(() => plans.SubmitAsync(Other, plan, _ct));
                    Require(await service.AcceptSubtaskAsync(next.Id, Other, legacy.Id, _ct) == null);
                    lease = await AcceptAsync(service, next, modern);
                    await ThrowsAsync<ArgumentException>(() => plans.SubmitAsync(Provider, Plan(next, lease), _ct));
                    var cpu = new KernelProfileDto(KernelProfileDto.Revision, KernelProfileDto.SpecializedShapes, 2)
                        { CpuOnly = true };
                    await ThrowsAsync<ArgumentException>(() => plans.SubmitAsync(Provider, Plan(next, lease, cpu), _ct));
                    plan = Plan(next, lease, KernelRuntimeDto.Current.Profile);
                    Require((await plans.SubmitAsync(Provider, plan, _ct)).Status == ExecutionPlanStatus.Ready);
                }

                Advance(10);
                var receipt = Result(lease, device: "compiler-cpu", outputs: Array.Empty<object>());
                Require(await service.CompleteSubtaskAsync(lease, receipt, _ct) is { TaskCompleted: false, Replay: false });
                Require(await service.CompleteSubtaskAsync(lease, receipt, _ct) is { Replay: true });
                foreach (var stage in plan.Stages)
                {
                    var item = Present(await PendingSgd(db, job.Id, _ct));
                    Require(PlanGraph.Metadata(item.ExecutionSpecJson).KernelProfile == KernelRuntimeDto.Current.Profile);
                    Require(await service.AcceptSubtaskAsync(item.Id, Other, legacy.Id, _ct) == null);
                    var run = await AcceptAsync(service, item, executor);
                    Advance(10);
                    var result = stage.IsTerminal ? Result(run, device: "gpu") :
                        Result(run, device: "gpu", outputs: stage.OutputNames.Select(name => new
                        {
                            tensorName = name, payloadType = "Binary", format = "igt", sha256 = new string('e', 64),
                            fileUrl = ArtifactReference.Create(job.Id, item.Id, TaskUploadFileType.Output, name, "igt")
                        }).ToArray());
                    Require(Present(await service.CompleteSubtaskAsync(run, result, _ct)).TaskCompleted == stage.IsTerminal);
                    Require(await service.CompleteSubtaskAsync(run, result, _ct) is { Replay: true });
                }
                var settled = await SettlementForRun(db, Requester, job.Id, _ct);
                Require(settled is { Status: TaskState.Completed, Debits: 3, Credits: 3, Debited: > 0 });
                if (priced)
                    Require(settled.Maximum == quote.Maximum && settled.Charge == settled.Debited && settled.Debited <= quote.Maximum);
            }
        }
        finally
        {
            LiveWorkers.Remove(executor);
            LiveWorkers.Remove(legacy);
        }
        Console.WriteLine("PASS accelerated V4 queue, strict receipt replay, final-attempt recovery and V5 settlement.");

        Entity.Task LegacyJob()
        {
            var job = Jobs();
            var compiler = job.Subtasks.Single();
            compiler.BatchGroupId = null;
            compiler.ExecutionSpecJson = """{"runMode":"compile","partitioning":{"enabled":true,"requestedStageCount":2,"microBatchCount":1}}""";
            compiler.Params = """{"inference":{"bindings":[{"tensorName":"input","payloadType":"Text","payload":"hello"}],"outputs":[{"tensorName":"token","payloadType":"Text"}]}}""";
            return job;
        }
    }
}
