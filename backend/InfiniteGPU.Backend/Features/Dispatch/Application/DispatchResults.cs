using InfiniteGPU.Backend.Data.Entities;
using InfiniteGPU.Backend.Features.Dispatch.Domain;

namespace InfiniteGPU.Backend.Features.Dispatch.Application;

public sealed record Assignment(Subtask Subtask, int Siblings, Guid LeaseId, string ConnectionId)
{
    internal StageCapacityDto[]? CompilerCapacities { get; init; }
    internal int? CompilerTensorBytes { get; init; }
    internal bool AllowIterationReuse { get; init; }
    internal long? GraphBytes { get; init; }
    internal ActivationLinkDto[]? ActivationLinks { get; init; }
    internal ActivationLinkDto? GuidanceLink { get; init; }

    internal WorkerLease ReceiverLease() => new(Subtask.Id, LeaseId, Subtask.DeviceId!.Value,
        Subtask.AssignedProviderId!, ConnectionId);
}
public sealed record Completion(Subtask Subtask, int Siblings, bool TaskCompleted, bool Replay);
public sealed record Failure(Subtask Subtask, int Siblings, bool WasReassigned, bool TaskFailed, string Reason);
public sealed record ProgressUpdate(Subtask Subtask, bool Changed);
