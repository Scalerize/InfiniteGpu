using System.Text.Json;
using InfiniteGPU.Backend.Features.ExecutionPlans.Domain;
using InfiniteGPU.Backend.Features.Inference.Application;
using InfiniteGPU.Backend.Features.Subtasks;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    internal async Task CpuPlacementAsync()
    {
        await SeedAsync();
        await using var db = database.Open();
        await LegacyAcceleratorPlansAsync(db);
        var plans = new ExecutionPlanService(db, database.Clock, dispatch: database.Options);
        var service = database.Service(db, plans: plans);
        var compilerPc = await ConnectAsync(db, "cpu-probe", Provider, Hardware(protocol: 5));
        var legacy = await ConnectAsync(db, "cpu-legacy", Other, Hardware(protocol: 4));
        var modern = Hardware(protocol: 5, execution: "gpu");
        var executor = await ConnectAsync(db, "cpu-stage", Other, modern);
        var source = new KernelProfileDto(KernelProfileDto.Revision, KernelProfileDto.SpecializedShapes, 1 << 1)
            { CpuOnly = true };
        var requested = new KernelProfileDto(KernelProfileDto.Revision, KernelProfileDto.ControlFlow, 1 << 7);
        int reads = -1;
        foreach (var target in new[] { "ordinary", "omitted", "partial", "gpu", "npu", "video" })
        {
            bool accelerated = target is "gpu" or "npu" or "video";
            KernelProfileDto? declared = target is "ordinary" or "omitted" ? null : requested;
            var job = Jobs();
            job.RequiresGpu = target == "gpu";
            job.RequiresNpu = target == "npu";
            job.RequiredVideoMemoryBytes = target == "video" ? GiB : 0;
            var compiler = job.Subtasks.Single();
            compiler.BatchGroupId = null;
            compiler.ExecutionSpecJson = JsonSerializer.Serialize(new
            {
                runMode = "compile",
                partitioning = new { enabled = true, requestedStageCount = 2, microBatchCount = 1 },
                kernelProfile = declared
            }, PlanGraph.Json);
            compiler.Params = """{"inference":{"bindings":[{"tensorName":"input","payloadType":"Text","payload":"hello"}],"outputs":[{"tensorName":"token","payloadType":"Text"}]}}""";
            db.Tasks.Add(job);
            await SaveAsync(db);

            var grant = Present(await service.AcceptSubtaskAsync(compiler.Id, Provider, compilerPc.Id, _ct));
            var lease = Lease(grant);
            var dto = SubtaskMapping.CreateDto(grant.Subtask);
            Require(dto.ExecutionSpec?.CompilerRequiresAccelerator == accelerated &&
                !dto.ResourceRequirements.ReservesAccelerator());
            Require(SubtaskMapping.CreateDto(grant.Subtask, isRequestorView: true)
                .ExecutionSpec?.CompilerRequiresAccelerator == false);
            if (accelerated)
            {
                foreach (var observed in new KernelProfileDto?[] { null, source, source with { Version = 2 } })
                    await ThrowsAsync<ArgumentException>(() => plans.SubmitAsync(Provider, Plan(compiler, lease, observed), _ct));
                Require(!await db.ExecutionPlans.AnyAsync(p => p.Id == compiler.Id, _ct));
                Require(await TestQueries.State(db, compiler.Id, _ct) is { Earnings: 0, Debits: 0 });
                if (target != "video")
                {
                    Require(await service.CancelTaskAsync(job.Id, Requester, _ct));
                    continue;
                }
            }

            var proof = target == "ordinary" ? null : target == "video" ? requested : source;
            var plan = Plan(compiler, lease, proof);
            database.Sql.Reset();
            Require((await plans.SubmitAsync(Provider, plan, _ct)).Status == ExecutionPlanStatus.Ready);
            var selected = Selects();
            if (reads == -1) reads = selected;
            Require(selected == reads && reads == 2);
            database.Sql.Reset();
            Require((await plans.SubmitAsync(Provider, plan, _ct)).Status == ExecutionPlanStatus.Ready);
            Require(Selects() == reads);
            if (proof != null)
                await ThrowsAsync<InvalidOperationException>(() => plans.SubmitAsync(Provider,
                    Plan(compiler, lease, accelerated ? KernelRuntimeDto.Current.Profile : null), _ct));
            Advance(10);
            Require(await service.CompleteSubtaskAsync(lease, Result(lease, device: "compiler-cpu", outputs: Array.Empty<object>()), _ct)
                is { TaskCompleted: false });

            foreach (var stage in plan.Stages)
            {
                var item = Present(await PendingSgd(db, job.Id, _ct));
                Require(PlanGraph.Metadata(item.ExecutionSpecJson).KernelProfile == KernelProfileDto.Merge(declared, proof));
                if (target == "video")
                {
                    Require(!item.RequiresGpu && item.RequiredVideoMemoryBytes == GiB);
                    Require(await service.AcceptSubtaskAsync(item.Id, Provider, compilerPc.Id, _ct) == null);
                    var small = await ConnectAsync(db, "low-video", Provider, modern with { AvailableVideoMemoryBytes = GiB });
                    Require(await service.AcceptSubtaskAsync(item.Id, Provider, small.Id, _ct) == null);
                    if (stage.Index == 0)
                    {
                        var backup = await ConnectAsync(db, "video-backup", Provider, modern);
                        var original = await AcceptAsync(service, item, backup);
                        Advance(2);
                        Require(await service.FailSubtaskAsync(original, _ct) is { WasReassigned: true });
                    }
                }
                if (proof != null)
                    Require(await service.AcceptSubtaskAsync(item.Id, Other, legacy.Id, _ct) == null);
                var worker = proof == null ? legacy : executor;
                var running = await AcceptAsync(service, item, worker);
                Advance(10);
                SubmitResultDto Report(WorkerLease current, string device) => stage.IsTerminal
                    ? Result(current, device: device)
                    : Result(current, device: device, outputs: stage.OutputNames.Select(name => new
                    {
                        tensorName = name, payloadType = "Binary", format = "igt", sha256 = new string('8', 64),
                        fileUrl = ArtifactReference.Create(job.Id, item.Id, TaskUploadFileType.Output, name, "igt")
                    }).ToArray());
                if (proof != null)
                {
                    if (proof.CpuOnly)
                        Require(await service.CompleteSubtaskAsync(running, Report(running, "gpu"), _ct) == null);
                    // Reuse the same device identity and current connection, but withdraw its V5 capability.
                    var down = await ConnectAsync(db, "cpu-stage", Other, modern with { KernelRuntime = null });
                    Require(down.Id == executor.Id && down.Capabilities?.ProtocolVersion == 4);
                    var stale = running with { ConnectionId = down.ConnectionId };
                    await CheckCpuArtifactAccessAsync(db, item, false);
                    database.Sql.Reset();
                    Require(await service.UpdateProgressAsync(stale, 20, _ct) == null);
                    Require(Selects() == 0);
                    database.Sql.Reset();
                    Require(await service.CompleteSubtaskAsync(stale, Report(stale, "cpu"), _ct) == null);
                    Require(Selects() == 1);
                    Require(await TestQueries.State(db, item.Id, _ct) is { LiveLeases: 1, Earnings: 0, Debits: 0 });
                    executor = await ConnectAsync(db, "cpu-stage", Other, modern);
                    running = running with { ConnectionId = executor.ConnectionId };
                    await CheckCpuArtifactAccessAsync(db, item, true);
                    database.Sql.Reset();
                    Require(await service.UpdateProgressAsync(running, 50, _ct) != null);
                    Require(Selects() == 1);
                }
                var answer = Report(running, "cpu");
                var receipt = Present(await service.CompleteSubtaskAsync(running, answer, _ct));
                Require(receipt.TaskCompleted == stage.IsTerminal && !receipt.Replay);
                Require(await service.CompleteSubtaskAsync(running, answer, _ct) is { Replay: true });
                Require(await TestQueries.State(db, item.Id, _ct) is { LiveLeases: 0, Earnings: 1, Debits: 1 });
            }
        }
        // A template model's source job can have a different identity. Access is
        // granted by a live, compatible consumer of this exact model reference.
        var template = Jobs();
        var direct = template.Subtasks.Single();
        direct.OnnxModelBlobUri = ArtifactReference.Create(Guid.NewGuid(), Guid.NewGuid(), TaskUploadFileType.Model,
            "model", "onnx");
        direct.ExecutionSpecJson = JsonSerializer.Serialize(new { runMode = "inference", kernelProfile = source }, PlanGraph.Json);
        db.Tasks.Add(template);
        await SaveAsync(db);
        var active = await AcceptAsync(service, direct, executor);
        await CheckCpuArtifactAccessAsync(db, direct, true);
        var previous = await ConnectAsync(db, "cpu-stage", Other, modern with { KernelRuntime = null });
        Require(previous.Id == executor.Id && previous.Capabilities?.ProtocolVersion == 4);
        await CheckCpuArtifactAccessAsync(db, direct, false);
        var restored = await ConnectAsync(db, "cpu-stage", Other, modern);
        await CheckCpuArtifactAccessAsync(db, direct, true);
        var resumed = active with { ConnectionId = restored.ConnectionId };
        Advance(10);
        Require(await service.CompleteSubtaskAsync(resumed, Result(resumed), _ct) is { TaskCompleted: true });

        var lost = Jobs();
        var orphan = lost.Subtasks.Single();
        orphan.ExecutionSpecJson = direct.ExecutionSpecJson;
        db.Tasks.Add(lost);
        await SaveAsync(db);
        var live = await AcceptAsync(service, orphan, restored);
        var downgraded = await ConnectAsync(db, "cpu-stage", Other, modern with { KernelRuntime = null });
        var withdrawn = live with { ConnectionId = downgraded.ConnectionId };
        Require(await service.FailSubtaskAsync(withdrawn, _ct) == null);
        Advance(_limits.LeaseSeconds + 1);
        var recovered = await service.RecoverExpiredAsync(_ct);
        Require(recovered.Count == 1 && recovered.Single().WasReassigned);
        Require(await TestQueries.State(db, orphan.Id, _ct) is
            { LiveLeases: 0, Earnings: 0, Debits: 0, Retry: true, Status: SubtaskStatus.Pending });
        var replacement = await ConnectAsync(db, "cpu-replacement", Provider, Hardware(protocol: 5));
        var retry = await AcceptAsync(service, orphan, replacement);
        Advance(10);
        Require(await service.CompleteSubtaskAsync(withdrawn, Result(withdrawn), _ct) == null);
        Require(await service.CompleteSubtaskAsync(retry, Result(retry), _ct) is { TaskCompleted: true });
        Require(await TestQueries.State(db, orphan.Id, _ct) is { LiveLeases: 0, Earnings: 1, Debits: 1 });
        Console.WriteLine("PASS revoked capability expires and reassigns without a duplicate receipt or debit.");
        Console.WriteLine("PASS V5/V4/V5 model and stage authorization, owner reads, stale upload refused before storage.");
        Console.WriteLine($"PASS CPU placement, missing and weakened declarations, legacy CPU, GPU/NPU/VRAM, " +
            $"V5 downgrade and restore, one debit per stage, selects per plan={reads}, replay={reads}.");

        int Selects() => database.Sql.Statements.Count(sql => sql.StartsWith("SELECT", StringComparison.Ordinal));
    }
}
