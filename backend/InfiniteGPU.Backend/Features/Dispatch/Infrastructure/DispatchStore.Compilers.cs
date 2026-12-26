using System.Text.Json;
using InfiniteGPU.Backend.Data.Entities;
using InfiniteGPU.Backend.Features.Dispatch.Application;

namespace InfiniteGPU.Backend.Features.Dispatch.Infrastructure;

public sealed partial class DispatchStore
{
    private sealed record Mode(string RunMode, OnnxCompilationDto? Compilation);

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
        var selection = new WorkerOffers.Request(WorkerOffers.Engine.Onnx, "", RunTarget.Network, null, "");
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
        bool pinned = JsonSerializer.Deserialize<Mode>(row.Work.ExecutionSpecJson, Json)?.Compilation?.Package != null;
        var options = new List<StageCapacityDto>();
        foreach (var pc in offers)
        {
            if (pinned && pc.ProtocolVersion < HardwareCapabilitiesDto.TensorProtocol ||
                !pc.Eligible(task.UserId, task.Personal, task.Mixed, task.ReferenceHourly)) continue;
            if (OnnxCompilerAdmission.Capacity(task, pc, safety) is { } capacity) options.Add(capacity);
        }
        // Never combine the RAM of one PC with the available disk of another PC.
        return options.OrderByDescending(c => c.MemoryBytes).ThenByDescending(c => c.DiskBytes)
            .Take(_limits.OfferLimit).ToArray();
    }
}
