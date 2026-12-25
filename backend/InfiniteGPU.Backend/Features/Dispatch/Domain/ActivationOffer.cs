using System.Text.Json;
using System.Text.Json.Nodes;
using InfiniteGPU.Backend.Features.Artifacts.Domain;

namespace InfiniteGPU.Backend.Features.Dispatch.Domain;

internal sealed record ActivationSlot(Guid ReceiverId, Guid LeaseId, Guid Receipt, bool Received = false);

internal sealed record ActivationJoin(Guid Gate, Guid Plan, Guid Stage, int First, int Count);

/// <summary>Validated producer report and per-window delivery state. Private until accepted.</summary>
internal sealed record ActivationOffer(Guid ProducerLease, AcceptedResult Result, ActivationSlot?[] Slots,
    ActivationJoin? Join = null)
{
    internal static ActivationOffer Read(string value) =>
        JsonSerializer.Deserialize<ActivationOffer>(value, JsonSerializerOptions.Web)
        ?? throw new InvalidDataException("Invalid activation manifest.");

    internal bool AllowsStorage(ArtifactAddress key)
    {
        if (key.FileType != TaskUploadFileType.Output || key.FileExtension != "igpa") return false;
        for (int i = 0; i < Slots.Length; ++i)
            if (Slots[i] == null && key.InputName == PipelinePartition.OutputName(i, Slots.Length)) return true;
        return false;
    }

    internal ProviderArtifact[] AwaitingStorage(ProviderArtifact[] files)
    {
        if (files.Length != Slots.Length) throw new InvalidDataException("Incorrect activation count.");
        return files.Where((_, i) => Slots[i]?.Received != true).ToArray();
    }

    // Only durable files belong in public completion events and downloadable subtask results.
    internal AcceptedResult PublishedResult()
    {
        if (!Slots.Any(slot => slot?.Received == true)) return Result;
        var report = JsonNode.Parse(Result.Json)!.AsObject();
        var outputs = report["outputs"]!.AsArray();
        for (int i = Slots.Length - 1; i >= 0; --i)
            if (Slots[i]?.Received == true)
                outputs.RemoveAt(i);
        return Result with { Json = report.ToJsonString(JsonSerializerOptions.Web) };
    }

    internal bool TryAcknowledge(Guid task, WorkerLease receiver, ActivationReceiptDto proof)
    {
        if ((uint)proof.OutputIndex >= (uint)Slots.Length || Slots[proof.OutputIndex] is not { Received: false } slot ||
            receiver.SubtaskId != slot.ReceiverId || receiver.LeaseId != slot.LeaseId ||
            proof.SubtaskId != receiver.SubtaskId || proof.LeaseId != receiver.LeaseId ||
            proof.Receipt == Guid.Empty || slot.Receipt != proof.Receipt) return false;

        using var report = JsonDocument.Parse(Result.Json);
        var output = report.RootElement.GetProperty("outputs")[proof.OutputIndex];
        if (output.GetProperty("bytes").GetInt64() != proof.Bytes ||
            !string.Equals(output.GetProperty("sha256").GetString(), proof.Sha256, StringComparison.OrdinalIgnoreCase) ||
            !ArtifactReference.TryParse(output.GetProperty("fileUrl").GetString(), out var file) ||
            file.TaskId != task || file.SubtaskId != proof.SourceId ||
            file.FileType != TaskUploadFileType.Output || file.FileExtension != "igpa") return false;
        Slots[proof.OutputIndex] = slot with { Received = true };
        return true;
    }
}
