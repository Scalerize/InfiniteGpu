namespace InfiniteGPU.Contracts.Models;

/// <summary>Immutable program and scalar objective for distributed differentiation.</summary>
public sealed record CapturedSgdDto(string ManifestUrl, string ManifestSha256,
    string ProgramUrl, string ProgramSha256, string TrainingUrl, bool TensorParallel)
{
    public string Loss { get; init; } = "";
    public string[] Gradients { get; init; } = [];
    public string GraphSha256 { get; init; } = "";
    public string CheckpointSha256 { get; init; } = "";
    public long CheckpointBytes { get; init; }
    /// <summary>The immutable base of a staged derivative. Only the parameter vector changes between rounds.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public OnnxPackageDto? Weights { get; init; }
}
