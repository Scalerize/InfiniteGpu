namespace InfiniteGPU.Compute.Hub;

public sealed partial record PipelineBundle
{
    // V2 workers also announce support for v1. The selected artifact, not the
    // client's version or task name, determines the minimum version of a lease.
    public const string ComponentRuntime = "dotnet-pipelines-v2";

    [System.Text.Json.Serialization.JsonIgnore]
    public string RequiredRuntime => RequiresComponentRuntime ? ComponentRuntime : Runtime;
}
