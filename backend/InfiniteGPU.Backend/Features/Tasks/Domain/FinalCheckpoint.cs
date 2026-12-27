using System.Text.Json;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Backend.Features.Tasks.Domain;

internal static class FinalCheckpoint
{
    internal const string Name = "updated_weights";
    private sealed record Report(Checkpoint[]? Outputs);
    private sealed record Checkpoint(string TensorName, string? FileUrl, string? Format, string? Sha256,
        long? Bytes, TrainingCheckpointReportDto? Training);

    // A public output contains one complete file. Never sign a compact update,
    // a contribution, or a worker's part of a distributed round.
    internal static ResultSource? Read(Guid task, Guid work, int rank, string? json)
    {
        var outputs = JsonSerializer.Deserialize<Report>(json ?? "{}", JsonSerializerOptions.Web)?.Outputs;
        // Older standalone trainers returned ordinary Output files. Let the
        // existing output reader validate and render that representation.
        if (rank == 0 && outputs?.Any(o => o is { TensorName: Name, Training: null } &&
            ArtifactReference.TryParse(o.FileUrl, out var file) && file.FileType == TaskUploadFileType.Output) == true)
            return null;

        if (rank is not (-1 or 0) || outputs is not [{ TensorName: Name, Format: null or "ckpt",
                Training: { Encoding: TrainingCheckpointEncoding.Complete, CheckpointBytes: > 0 } report } output] ||
            report.ShardIndex != rank || !TrainingShardPlanner.IsDigest(report.CheckpointSha256) ||
            !ArtifactReference.TryParse(output.FileUrl, out var address) ||
            address.TaskId != task || address.SubtaskId != work || address.FileType != TaskUploadFileType.CheckpointShard ||
            address.InputName != (rank == -1 ? "aggregate" : "worker-0") || address.FileExtension != "ckpt" ||
            output.Bytes.HasValue && output.Bytes != report.CheckpointBytes ||
            output.Sha256 != null && !output.Sha256.Equals(report.CheckpointSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Invalid final training checkpoint.");
        return new(address, report.CheckpointSha256, report.CheckpointBytes);
    }
}
