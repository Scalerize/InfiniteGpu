using System.Text.Json;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines.Runtime;

internal sealed record SpatialCapture(string Work, string Model, PipelineRequest Request, PipelineRuntimeLimits Limits,
    PipelineStage Stage, SpatialGeneration Spatial)
{
    internal static SpatialCapture Open(string directory, int index)
    {
        string work = Path.Combine(directory, $"stage-{index}-0");
        string model = Path.Combine(directory, $"weights-stage-{index}");
        var request = JsonSerializer.Deserialize<PipelineRequest>(File.ReadAllBytes(Path.Combine(work, "request.json")),
            JsonSerializerOptions.Web) ?? throw new InvalidDataException("Missing spatial request.");
        var limits = request.Parameters.Pipeline.Limits ?? throw new InvalidDataException("Missing spatial limits.");
        var partition = request.Parameters.Partition ?? throw new InvalidDataException("Missing spatial partition.");
        if (index != partition.Index || (uint)index >= (uint)partition.Stages.Length || request.Threads <= 0)
            throw new InvalidDataException("Invalid captured stage.");
        using var description = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(model, "config.json")));
        var spatial = PipelineNetwork.FromConfig(description.RootElement).Spatial
            ?? throw new InvalidDataException("Expected a spatial checkpoint.");
        return new(work, model, request, limits, partition.Stages[index], spatial);
    }
}
