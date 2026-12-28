using System.Text.Json;
using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Backend.Features.Pricing.Domain;
using InfiniteGPU.Backend.Features.Pricing.Infrastructure;
using InfiniteGPU.Backend.Features.Subtasks;
using InfiniteGPU.Desktop.Services;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private async Task CheckProcessorFloorAsync(AppDbContext db, TaskAssignmentService service,
        FrozenPrice price, HardwareCapabilitiesDto dual)
    {
        var baseline = new[] { SampleTiming("MatMul", 5_000_000), SampleTiming("Gemm", 5_000_000) };
        var weak = dual with
        {
            CpuEstimatedTops = 1, GpuEstimatedTops = 8, NpuEstimatedTops = 12,
            Engines = Present(dual.Engines) with
            {
                OnnxTimings = new(baseline, [SampleTiming("MatMul", 20_000)], [SampleTiming("Gemm", 25_000)])
            }
        };
        var hint = new GraphWorkloadDto(LargeWork, 1 << 20, 1, new(LargeWork, 0, 0, 0, 0));
        async Task<Subtask> SubmitAsync(RunTarget target, string family, double minimum)
        {
            var task = Jobs();
            var job = task.Subtasks.Single();
            job.RequiredComputeTops = task.RequiredComputeTops = minimum;
            job.ResourceSafetyFactor = .5m;
            var work = hint with { Arithmetic = default(Fp32Workload).Add(family, LargeWork) };
            job.ExecutionSpecJson = JsonSerializer.Serialize(new
            {
                runMode = "inference", kernelProfile = KernelProfileDto.WithWork(null, work)
            }, JsonSerializerOptions.Web);
            await RunAdmission.SaveAsync(db, task, price, new RunContext { Target = target }, _ct);
            db.ChangeTracker.Clear();
            return job;
        }

        foreach (var target in new[] { RunTarget.Network, RunTarget.Personal, RunTarget.Mixed })
        {
            var owner = target == RunTarget.Personal ? Requester : Provider;
            var name = "minimum-" + target;
            var pc = await ConnectAsync(db, name, owner, weak);
            LiveWorkers.Register(pc);
            try
            {
                var request = new WorkerOffers.Request(WorkerOffers.Engine.Onnx, Requester, target, 0, "");
                var offers = WorkerOffers.ReadAsync(db, Now.AddMinutes(-1), [], request, _ct, [pc.Id]);
                var first = await offers.SingleAsync(_ct);
                Require(OnnxCompilerAdmission.Capacity(5, 0, false, false, first, .5m, inference: false) == null &&
                    OnnxCompilerAdmission.Capacity(5, 0, false, false, first, .5m,
                        profile: KernelRuntimeDto.Current.Profile with { CpuOnly = true }) == null &&
                    OnnxCompilerAdmission.Capacity(5, 0, false, false, first, .5m) != null);
                foreach (var (family, chip, minimum) in new[] { ("MatMul", "gpu", 5), ("Gemm", "npu", 9) })
                {
                    var job = await SubmitAsync(target, family, minimum);
                    var grant = Present(await service.AcceptSubtaskAsync(job.Id, owner, pc.Id, _ct));
                    var lease = Lease(grant);
                    var dto = SubtaskMapping.CreateDto(grant.Subtask);
                    var resources = Present(dto.ResourceRequirements);
                    Require(resources.MinimumComputeTops == minimum && resources.RamBytes == GiB + OnnxMemory.AcceleratorOverhead &&
                        resources.RequiresGpu == (chip == "gpu") && resources.RequiresNpu == (chip == "npu") &&
                        resources.VideoMemoryBytes == (chip == "gpu" ? GiB : 0) && grant.GraphBytes == GiB &&
                        dto.ExecutionState?.AutomaticOnnx == null && !grant.Subtask.RequiresGpu && !grant.Subtask.RequiresNpu &&
                        !SubtaskMapping.CreateDto(grant.Subtask, isRequestorView: true).ResourceRequirements.ReservesAccelerator());
                    Require(LeaseCapacity.Check(dto, 16 * GiB, 8 * GiB, 2 * GiB, false, chip == "npu") == default);
                    bool unavailable = false;
                    try { LeaseCapacity.Check(dto, 16 * GiB, 8 * GiB, 0, false, false); }
                    catch (InvalidOperationException) { unavailable = true; }
                    Require(unavailable, "The worker must reject a lost mandatory accelerator before compilation.");
                    Require(await service.UpdateProgressAsync(lease, 5, _ct) != null);
                    var active = await offers.SingleAsync(_ct);
                    Require(active.Ram == 14 * GiB - 2 * OnnxMemory.AcceleratorOverhead &&
                        active.Video == (chip == "gpu" ? 0 : 2 * GiB) && active.UsedTops == minimum &&
                        OnnxCompilerAdmission.Capacity(8, 0, false, false, active, .5m) == null);
                    var competing = await SubmitAsync(target, "Gemm", 8);
                    Require(await service.AcceptSubtaskAsync(competing.Id, owner, pc.Id, _ct) == null);
                    Require(await service.CancelTaskAsync(competing.TaskId, Requester, _ct));
                    Advance(2);
                    foreach (string wrong in new[] { "cpu", chip == "gpu" ? "npu" : "gpu" })
                        Require(await service.CompleteSubtaskAsync(lease, Result(lease, 1, wrong, .1), _ct) == null);
                    Require(Present(await service.CompleteSubtaskAsync(lease, Result(lease, 1, chip, .1), _ct)).TaskCompleted);
                    var receipt = await SettlementForRun(db, Requester, job.TaskId, _ct);
                    Require(receipt.Maximum == (target == RunTarget.Personal ? 0 : price.Maximum) &&
                        receipt.Debited <= receipt.Maximum && (await FinancialStateAsync(db)).Reserved == 0);
                }

                // A faster secondary chip only counts for a supported operation.
                var wrongFamily = await SubmitAsync(target, "MatMul", 9);
                Require(await service.AcceptSubtaskAsync(wrongFamily.Id, owner, pc.Id, _ct) == null);
                Require(await service.CancelTaskAsync(wrongFamily.TaskId, Requester, _ct));
                var original = await SubmitAsync(target, "MatMul", 5);
                var assigned = Present(await service.AcceptSubtaskAsync(original.Id, owner, pc.Id, _ct));
                var replacement = await RecoverOnnxLeaseAsync(db, service, assigned, pc, name,
                    weak with { CpuEstimatedTops = 6, GpuEstimatedTops = 2, NpuEstimatedTops = 3 });
                var dto2 = SubtaskMapping.CreateDto(replacement.Subtask);
                Require(!dto2.ResourceRequirements.ReservesAccelerator() && dto2.ExecutionState?.AutomaticOnnx == null);
                Advance(2);
                var renewed = Lease(replacement);
                Require(await service.CompleteSubtaskAsync(renewed, Result(renewed, 1, "gpu", .1), _ct) == null);
                Require(Present(await service.CompleteSubtaskAsync(renewed, Result(renewed, 1, "cpu", .1), _ct)).TaskCompleted);
                Console.WriteLine($"PASS ONNX {target} positive minimum, qualified GPU or secondary NPU only, driver and active minima, CPU denied until re-election, price intact.");
            }
            finally { LiveWorkers.Remove(pc); }
        }
    }
}
