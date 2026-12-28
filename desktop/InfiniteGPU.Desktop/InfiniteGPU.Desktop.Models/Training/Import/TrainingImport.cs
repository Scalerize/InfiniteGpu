using System;
using System.Text.Json.Serialization;
using InfiniteGPU.Desktop.Services.Partitioning;

namespace InfiniteGPU.Desktop.Services;

internal sealed record TrainingImport(Guid TaskId, Guid? SubtaskId, int MaxModelMiB, bool Personal,
    TrainingObjective Objective, string? SourceSha256, bool Partition = false, bool TensorParallel = false,
    HubTrainingSource? Hub = null, int MaxExternalModelGiB = 0, ModuleCheckpoint? Checkpoint = null)
{
    [JsonIgnore] internal long ExternalBytes => (long)Math.Clamp(MaxExternalModelGiB, 0, 512) << 30;
    [JsonIgnore] internal bool Local { get; init; }
    [JsonIgnore] internal LocalModuleBundle? ApprovedProgram { get; init; }
}
