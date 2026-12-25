using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Backend.Features.Templates.Application;

internal interface IPipelineCapacityReader
{
    Task<PipelineDevice[]> ReadAsync(string owner, RunTarget target, decimal hourly, string checkpoint,
        CancellationToken ct);
}
