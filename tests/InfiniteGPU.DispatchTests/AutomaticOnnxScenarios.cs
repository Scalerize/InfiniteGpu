using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Backend.Features.Pricing.Domain;
using InfiniteGPU.Backend.Features.Pricing.Infrastructure;
using InfiniteGPU.Backend.Features.Subtasks;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    public async Task AutomaticOnnxAsync()
    {
        await SeedAsync();
        await using var db = database.Open();
        var service = database.Service(db);
        var dual = Hardware(slots: 2, execution: "gpu") with
        {
            AutomaticOnnx = true, GpuName = "GPU", GpuEstimatedTops = 20, NpuName = "NPU",
            NpuVerified = true, NpuEstimatedTops = 50, AvailableVideoMemoryBytes = 2 * GiB
        };
        var registry = database.Registry(db);
        foreach (var invalid in new[] { dual with { ProtocolVersion = 4 }, dual with { ProtocolVersion = 5 }, dual with { KernelRuntime = null },
                     dual with { CpuEstimatedTops = null }, dual with { ExecutionProvider = "cpu" } })
            Require(await registry.JoinAsync(Provider, "invalid", "invalid", invalid, _ct) == null);

        var price = new RateCard { GpuMultiplier = 2m, NpuMultiplier = 3m }.Compute(1, GiB, 0, false, false);
        async Task<Assignment> GrantAsync(WorkerConnection worker, RunTarget destination, bool cpuOnly = false)
        {
            var job = Jobs();
            var subtask = job.Subtasks.Single();
            subtask.ResourceSafetyFactor = .5m;
            if (cpuOnly)
                subtask.ExecutionSpecJson = """{"runMode":"inference","kernelProfile":{"cpuOnly":true}}""";
            await RunAdmission.SaveAsync(db, job, price, new RunContext { Target = destination }, _ct);
            db.ChangeTracker.Clear();
            return Present(await service.AcceptSubtaskAsync(subtask.Id, worker.ProviderId, worker.Id, _ct));
        }

        foreach (var target in new[] { RunTarget.Network, RunTarget.Personal, RunTarget.Mixed })
        {
            string owner = target == RunTarget.Personal ? Requester : Provider;
            string name = "auto-onnx-" + target;
            var pc = await ConnectAsync(db, name, owner, dual);
            LiveWorkers.Register(pc);
            try
            {
                var first = await GrantAsync(pc, target);
                var dto = SubtaskMapping.CreateDto(first.Subtask);
                Require(dto.ExecutionState?.AutomaticOnnx == new AutomaticOnnxDto(true, true) &&
                    !dto.ResourceRequirements.ReservesAccelerator());
                var lease = Lease(first);
                Require(await service.UpdateProgressAsync(lease, 5, _ct) != null);
                var trace = new SqlTrace { CaptureNextSelect = true };
                await using (var read = database.Open(trace))
                {
                    var state = Present(await DispatchQueries.Lease(read, lease.LeaseId, lease.SubtaskId,
                        lease.DeviceId, lease.ProviderId, lease.ConnectionId, _ct));
                    Require(state.AutomaticClient && state.AutomaticGpu && state.AutomaticNpu);
                    Require(trace.Statements is [var sql] && sql.Contains("[ExecutionStateJson]") &&
                        sql.Contains("[HardwareCapabilitiesJson]") && sql.Contains("[LastConnectionId]"));
                    await trace.InspectPlanAsync($"ONNX {target} accelerator grant", read, _ct);
                }
                var request = new WorkerOffers.Request(WorkerOffers.Engine.Onnx, Requester, target, 0, "");
                var spare = await WorkerOffers.ReadAsync(db, Now.AddMinutes(-1), [], request, _ct, [pc.Id]).SingleAsync(_ct);
                Require(spare.Video == 0 && spare.Ram == 14 * GiB - 2 * OnnxMemory.AcceleratorOverhead);
                var second = await GrantAsync(pc, target);
                Require(SubtaskMapping.CreateDto(second.Subtask).ExecutionState?.AutomaticOnnx == new AutomaticOnnxDto(false, true));
                Advance(2);
                var overBudget = new SubmitResultDto
                {
                    SubtaskId = lease.SubtaskId, LeaseId = lease.LeaseId, CompletedAtUtc = database.Clock.GetUtcNow(),
                    Metrics = new() { Device = "gpu", DurationSeconds = 1, AcceleratorBytes = GiB + 1 },
                    Outputs = Result(lease).Outputs
                };
                Require(await service.CompleteSubtaskAsync(lease, overBudget, _ct) == null);
                Require(await service.CompleteSubtaskAsync(Lease(second), Result(Lease(second), 1, "gpu", .1), _ct) == null);
                await CompleteAsync(second, "npu", target);
                await CompleteAsync(first, "gpu", target);
                var cpu = await GrantAsync(pc, target, cpuOnly: true);
                Require(SubtaskMapping.CreateDto(cpu.Subtask).ExecutionState?.AutomaticOnnx == null);
                Advance(2);
                Require(await service.CompleteSubtaskAsync(Lease(cpu), Result(Lease(cpu), 1, "gpu", .1), _ct) == null);
                await CompleteAsync(cpu, "cpu", target);
                var fallback = await GrantAsync(pc, target);
                Advance(2);
                await CompleteAsync(fallback, "cpu", target);
                Console.WriteLine($"PASS ONNX {target} automatic CPU/GPU/NPU, active VRAM, CPU-only, no surcharge.");
                var before = await FinancialStateAsync(db);
                await SetBalanceAsync(db, 0m);
                if (target != RunTarget.Personal)
                {
                    try
                    {
                        await RunAdmission.SaveAsync(db, Jobs(), price, new RunContext { Target = target }, _ct);
                        throw new InvalidOperationException("Unfunded inference accepted.");
                    }
                    catch (AdmissionException error) when (error.Status == 402) { }
                    db.ChangeTracker.Clear();
                    Require((await FinancialStateAsync(db)).Reserved == 0);
                    await SetBalanceAsync(db, before.Balance);
                }
                var original = await GrantAsync(pc, target);
                var held = await FinancialStateAsync(db);
                Require(held.Reserved == (target == RunTarget.Personal ? 0m : price.Maximum));
                var recovered = await RecoverOnnxLeaseAsync(db, service, original, pc, name, Hardware());
                Advance(2);
                var stale = Lease(original);
                Require(await service.CompleteSubtaskAsync(stale, Result(stale, 1, "cpu", .1), _ct) == null);
                await CompleteAsync(recovered, "cpu", target);
                var active = Lease(recovered);
                Require(await service.CompleteSubtaskAsync(active, Result(active, 1, "cpu", .1), _ct) is { Replay: true });
                var settled = await FinancialStateAsync(db);
                var totals = await SettlementForRun(db, Requester, original.Subtask.TaskId, _ct);
                int payments = target == RunTarget.Personal ? 0 : 1;
                Require(settled.Reserved == 0 && held.Balance - settled.Balance == totals.Debited &&
                    totals.Debited <= held.Reserved && totals.Debits == payments && totals.Credits == payments);
                if (target == RunTarget.Personal) await SetBalanceAsync(db, before.Balance);
                Console.WriteLine($"PASS ONNX {target} disconnected PC, profile loss, timeout, CPU replacement, replay and balance.");
            }
            finally { LiveWorkers.Remove(pc); }
        }

        var unified = dual with
        {
            ProtocolVersion = 6, DeviceKind = ClientDeviceKind.Desktop, OperatingSystem = DeviceOperatingSystem.Windows,
            AvailableRamBytes = 3 * GiB,
            NpuEstimatedTops = null, Engines = new(WorkerEngineProfileDto.Revision)
                { OnnxInference = true, GpuVerified = true, AcceleratorsAllowed = true, UnifiedMemory = true,
                    Limits = new(16 * GiB, 8 * GiB, 128 * GiB, null) }
        };
        var limited = await ConnectAsync(db, "unified-no-headroom", Provider, unified);
        LiveWorkers.Register(limited);
        try
        {
            var cpuOnly = await GrantAsync(limited, RunTarget.Network);
            Require(SubtaskMapping.CreateDto(cpuOnly.Subtask).ExecutionState?.AutomaticOnnx == null);
            Advance(2);
            Require(await service.CompleteSubtaskAsync(Lease(cpuOnly), Result(Lease(cpuOnly), 1, "npu", .1), _ct) == null);
            await CompleteAsync(cpuOnly, "cpu", RunTarget.Network);
        }
        finally { LiveWorkers.Remove(limited); }
        Console.WriteLine("PASS ONNX unified memory, no FP32 NPU measurement, retired and malformed claims.");
        var consent = await ConnectAsync(db, "auto-consent", Provider, dual);
        LiveWorkers.Register(consent);
        try
        {
            var grant = await GrantAsync(consent, RunTarget.Network);
            var lease = Lease(grant);
            var withdrawn = await ConnectAsync(db, "auto-consent", Provider, dual with { AutomaticOnnx = false });
            Require(withdrawn.Id == consent.Id);
            var current = lease with { ConnectionId = withdrawn.ConnectionId };
            Require(await service.UpdateProgressAsync(current, 5, _ct) == null);
            Advance(2);
            Require(await service.CompleteSubtaskAsync(current, Result(current, 1, "gpu", .1), _ct) == null);
            Require(await service.CancelTaskAsync(grant.Subtask.TaskId, Requester, _ct));
            var old = await GrantAsync(withdrawn, RunTarget.Network);
            Require(SubtaskMapping.CreateDto(old.Subtask).ExecutionState?.AutomaticOnnx == null);
            Advance(2);
            await CompleteAsync(old, "cpu", RunTarget.Network);
        }
        finally { LiveWorkers.Remove(consent); }
        Console.WriteLine("PASS ONNX consent revoked after reconnect and new grant remains CPU.");
        await CheckGraphRankingAsync(db, service, price);
        await CheckProcessorFloorAsync(db, service, price, dual);

        async Task CompleteAsync(Assignment grant, string device, RunTarget target)
        {
            var lease = Lease(grant);
            Require(Present(await service.CompleteSubtaskAsync(lease, Result(lease, 1, device, .1), _ct)).TaskCompleted);
            var settled = await SettlementForRun(db, Requester, grant.Subtask.TaskId, _ct);
            Require(settled.Maximum == (target == RunTarget.Personal ? 0m : price.Maximum) &&
                settled.Charge == settled.Debited && settled.Debited <= settled.Maximum);
        }
    }
}
