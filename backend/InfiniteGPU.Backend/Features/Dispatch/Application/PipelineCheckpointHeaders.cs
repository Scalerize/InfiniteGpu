namespace InfiniteGPU.Backend.Features.Dispatch.Application;

/// <summary>Lookup of pinned, public model metadata. Must never block on a remote repository.</summary>
public delegate IReadOnlyDictionary<string, byte[]>? PipelineCheckpointHeaders(string modelUri);
