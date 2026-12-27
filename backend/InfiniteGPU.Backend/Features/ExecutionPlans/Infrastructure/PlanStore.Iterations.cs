using InfiniteGPU.Backend.Features.Dispatch.Infrastructure;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Backend.Features.ExecutionPlans.Infrastructure;

internal sealed partial class PlanStore
{
    private sealed record IterationRequirements(string Owner, bool Personal, bool Mixed, decimal Hourly, decimal Safety,
        double Tops, double Network, bool Gpu, bool Npu, long VideoBytes);

    // Every continuation has precisely the first body's digest and resource envelope.
    // Reuse the compiled, paged dispatch query and stop once both distinct programs
    // are placeable. A new V5 offer can replace the one seen by the compiler.
    private async Task CheckIterationCapacityAsync(ExecutionPlanSubmissionDto plan, IterationRequirements job,
        DateTime now, CancellationToken token)
    {
        var pending = plan.Stages.Where(s => s.Index < 2)
            .Select(s => (Ram: Math.Max(checked(2 * s.ModelSizeBytes), s.EstimatedPeakMemoryBytes),
                Disk: StageCapacityDto.RequiredDisk(s.ModelSizeBytes))).ToList();
        var target = job.Personal ? RunTarget.Personal : job.Mixed ? RunTarget.Mixed : RunTarget.Network;
        var request = new WorkerOffers.Request(WorkerOffers.Engine.Onnx, job.Owner, target, job.Hourly, "");
        var since = now.AddMinutes(-dispatch.MaxProfileAgeMinutes);
        await foreach (var pc in WorkerOffers.ReadAsync(db, since, [plan.CompilerSubtaskId], request, token))
        {
            if (pc.ProtocolVersion < HardwareCapabilitiesDto.CaptureProtocol ||
                !pc.Eligible(job.Owner, job.Personal, job.Mixed, job.Hourly) ||
                OnnxCompilerAdmission.Capacity(job.Tops, job.Network, job.Gpu, job.Npu, pc, job.Safety, job.VideoBytes)
                    is not { } capacity) continue;
            pending.RemoveAll(stage => stage.Ram <= capacity.MemoryBytes && stage.Disk <= capacity.DiskBytes);
            if (pending.Count == 0) return;
        }
        throw new InvalidOperationException("No compatible offer can execute the requested iteration stages.");
    }
}
