using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Backend.Features.Templates.Application;

internal interface IPipelineCapacityReader
{
    Task<PipelineDevice[]> ReadAsync(string owner, bool personal, decimal hourly, string checkpoint,
        CancellationToken ct);
}
