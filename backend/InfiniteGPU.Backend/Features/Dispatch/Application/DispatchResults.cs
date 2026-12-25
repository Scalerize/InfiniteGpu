using InfiniteGPU.Backend.Data.Entities;

namespace InfiniteGPU.Backend.Features.Dispatch.Application;

public sealed record Assignment(Subtask Subtask, int Siblings, Guid LeaseId, string ConnectionId)
{
    internal StageCapacityDto[]? CompilerCapacities { get; init; }
    internal long? GraphBytes { get; init; }
}
public sealed record Completion(Subtask Subtask, int Siblings, bool TaskCompleted, bool Replay);
public sealed record Failure(Subtask Subtask, int Siblings, bool WasReassigned, bool TaskFailed, string Reason);
public sealed record ProgressUpdate(Subtask Subtask, bool Changed);
