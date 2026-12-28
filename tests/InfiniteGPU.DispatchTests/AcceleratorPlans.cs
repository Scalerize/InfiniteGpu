using InfiniteGPU.Backend.Features.ExecutionPlans.Domain;
using InfiniteGPU.Backend.Features.Pricing.Domain;
using InfiniteGPU.Backend.Features.Pricing.Infrastructure;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private async Task AcceleratorPlansAsync(AppDbContext db)
    {
        var plans = new ExecutionPlanService(db, database.Clock, dispatch: database.Options);
        var service = database.Service(db, plans: plans);
        var hardware = Hardware(execution: "gpu") with { NpuVerified = true, NpuName = "NPU" };
        foreach (int retired in new[] { 4, 5 })
            Require(await database.Registry(db).JoinAsync(Other, "accelerator", "retired",
                hardware with { ProtocolVersion = retired }, _ct) == null);
        var decoder = await ConnectAsync(db, "decoder-only", Other, DecoderOnly());
        var executor = await ConnectAsync(db, "accelerator", Other,
            hardware with { AvailableVideoMemoryBytes = 2 * GiB });
        var compilerPc = await ConnectAsync(db, "compiler", Provider, Hardware());
        LiveWorkers.Register(decoder);
        LiveWorkers.Register(executor);
        try
        {
            foreach (string reservation in new[] { "gpu", "npu", "video" })
            {
                var job = CompilerJob();
                job.RequiresGpu = reservation == "gpu";
                job.RequiresNpu = reservation == "npu";
                job.RequiredVideoMemoryBytes = reservation == "video" ? GiB : 0;
                db.Tasks.Add(job);
                await SaveAsync(db);
                var id = job.Subtasks.Single().Id;
                Require(await service.AcceptSubtaskAsync(id, Other, decoder.Id, _ct) == null);
                var grant = Present(await service.AcceptSubtaskAsync(id, Provider, compilerPc.Id, _ct));
                // The compiler must not include memory unavailable to the executor.
                Require(grant.CompilerCapacities is { Length: 1 } capacities &&
                    (reservation != "gpu" || capacities[0].MemoryBytes <= 2 * GiB));
                Require(await service.CancelTaskAsync(job.Id, Requester, _ct));
            }

            foreach (bool priced in new[] { true, false })
            {
                var job = CompilerJob();
                job.RequiresGpu = true;
                var compiler = job.Subtasks.Single();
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
                var lease = await AcceptAsync(service, compiler, compilerPc);
                await ThrowsAsync<ArgumentException>(() => plans.SubmitAsync(Provider, Plan(compiler, lease), _ct));
                var cpu = new KernelProfileDto(KernelProfileDto.Revision, KernelProfileDto.SpecializedShapes, 2)
                    { CpuOnly = true };
                await ThrowsAsync<ArgumentException>(() => plans.SubmitAsync(Provider, Plan(compiler, lease, cpu), _ct));
                var plan = Plan(compiler, lease, KernelRuntimeDto.Current.Profile);
                Require((await plans.SubmitAsync(Provider, plan, _ct)).Status == ExecutionPlanStatus.Ready);
                await ThrowsAsync<UnauthorizedAccessException>(() => plans.SubmitAsync(Other, plan, _ct));
                Require((await plans.SubmitAsync(Provider, plan, _ct)).Status == ExecutionPlanStatus.Ready);
                Advance(10);
                var receipt = Result(lease, device: "compiler-cpu", outputs: Array.Empty<object>());
                Require(await service.CompleteSubtaskAsync(lease, receipt, _ct) is { TaskCompleted: false, Replay: false });
                Require(await service.CompleteSubtaskAsync(lease, receipt, _ct) is { Replay: true });
                foreach (var stage in plan.Stages)
                {
                    var item = Present(await PendingSgd(db, job.Id, _ct));
                    Require(PlanGraph.Metadata(item.ExecutionSpecJson).KernelProfile == KernelRuntimeDto.Current.Profile);
                    Require(await service.AcceptSubtaskAsync(item.Id, Other, decoder.Id, _ct) == null);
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
            LiveWorkers.Remove(decoder);
        }
        Console.WriteLine("PASS V6 accelerator queue, capability rejection, strict receipt replay and settlement.");

        Entity.Task CompilerJob()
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
