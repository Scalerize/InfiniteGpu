namespace InfiniteGPU.Backend.Features.Templates.Application;

internal interface IPipelineCapacityReader
{
    Task<PipelineCapacity> ReadAsync(string owner, RunTarget target, decimal hourly, string checkpoint,
        CancellationToken ct, bool requiresComponents = false);
}
