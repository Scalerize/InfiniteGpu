using InfiniteGPU.Backend.Features.Dispatch.Domain;

namespace InfiniteGPU.Backend.Features.Dispatch.Application;

internal sealed record ActivationProposal(LeaseSnapshot Work, PipelinePartition Partition, AcceptedResult Result,
    int OutputCount, Guid[] Peers);

internal sealed record ActivationAssignment(Assignment Grant, int OutputIndex, int InputIndex, Guid Receipt);
internal sealed record ActivationConfirmation(Completion? Completed);
