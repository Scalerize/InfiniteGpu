using System.Text.Json;
using InfiniteGPU.Backend.Data.Entities;
using InfiniteGPU.Backend.Features.Dispatch.Application;

namespace InfiniteGPU.Backend.Features.Dispatch.Infrastructure;

public sealed partial class DispatchStore
{
    private sealed record Mode(string RunMode);

    private static bool IsCompiler(Subtask job) =>
        !job.Pipeline && !job.Cooperative && job.ExecutionStageId == null && job.OnnxModelBlobUri != null &&
        job.ExecutionSpecJson is { Length: > 0 } json && JsonSerializer.Deserialize<Mode>(json, Json)?.RunMode == "compile";

    private async Task<Dictionary<Guid, StageCapacityDto[]>?> CompilerCapacitiesAsync(
        IReadOnlyList<DispatchRow> rows, DateTime now, CancellationToken ct)
    {
        var compilers = rows.Where(r => IsCompiler(r.Work)).ToArray();
        if (compilers.Length == 0) return null;
        var ids = compilers.Select(r => r.Work.Id).ToArray();
        var since = now.AddMinutes(-_limits.MaxProfileAgeMinutes);
        var offers = new List<WorkerOffers.Offer>();
        var selection = new WorkerOffers.Request(WorkerOffers.Engine.Onnx, "", false, null, "");
        var local = compilers.All(r => r.Parent.Personal)
            ? LiveWorkers.OwnedBy(compilers.Select(r => r.Parent.UserId).Distinct()) : null;
        await foreach (var offer in WorkerOffers.ReadAsync(db, since, ids, selection, ct, local))
            offers.Add(offer);
        return compilers.ToDictionary(r => r.Work.Id, r => EligibleCapacities(r, offers));
    }

    private StageCapacityDto[] EligibleCapacities(DispatchRow row, List<WorkerOffers.Offer> offers)
    {
        var task = row.Parent;
        var safety = row.Work.ResourceSafetyFactor;
        var options = new List<StageCapacityDto>();
        foreach (var pc in offers)
        {
            if (task.Personal ? pc.Owner != task.UserId :
                pc.PersonalOnly || pc.Owner == task.UserId || pc.MinimumHourly > task.ReferenceHourly) continue;
            if (task.RequiredComputeTops > (pc.Tops ?? 0) || task.RequiredNetworkMbps > (pc.Network ?? 0)) continue;
            if (task.RequiresGpu && !(pc.Gpu && pc.Provider == "gpu" && pc.Video > 0)) continue;
            if (task.RequiresNpu && !(pc.Npu && (pc.Provider == "npu" || pc.Provider == "gpu" && task.RequiredComputeTops <= 0)))
                continue;
            long ram = OnnxMemory.GraphCapacity((long)(pc.Ram * safety), task.RequiresGpu || task.RequiresNpu);
            if (task.RequiresGpu) ram = Math.Min(ram, (long)(pc.Video * safety));
            long disk = (long)(pc.Disk * safety);
            if (ram > 0 && disk >= StageCapacityDto.RequiredDisk(0)) options.Add(new(ram, disk));
        }
        // Never combine the RAM of one PC with the available disk of another PC.
        return options.OrderByDescending(c => c.MemoryBytes).ThenByDescending(c => c.DiskBytes)
            .Take(_limits.OfferLimit).ToArray();
    }
}
