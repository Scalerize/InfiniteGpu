using InfiniteGPU.Backend.Features.Inference.Domain;

namespace InfiniteGPU.Backend.Features.Inference.Application;

internal interface IInferenceStore
{
    Task<Definition> DescribeAsync(string owner, Guid taskId, CancellationToken ct);
    Task<Accepted> QueueAsync(string owner, Submission request, long binaryBytes, CancellationToken ct);
    Task<Snapshot[]> ReadAsync(string owner, Guid[] ids, CancellationToken ct);
}
