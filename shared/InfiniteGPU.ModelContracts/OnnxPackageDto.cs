namespace InfiniteGPU.Contracts.Models;

/// <summary>A public Hub graph at an immutable revision. No authorization data or URL is accepted.</summary>
public sealed record OnnxPackageDto(string Repository, string Revision, string File, long GraphBytes,
    string? Digest, long WeightBytes)
{
    /// <summary>The graph was captured locally. All its external parameters must bind by name to public SafeTensors.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool Captured { get; init; }
    /// <summary>Optional pinned owner/repo@commit/file references for the generated adapter slots, in order.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string[]? WeightOrigins { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public TokenDecoder? TextDecoder { get; init; }
    public const string DecoderMarker = "\"textDecoder\":{";
    public const string CaptureMarker = "\"captured\":true";
    public const string MetadataKey = "onnxpackage";
    public const int MaxGraphBytes = 128 << 20;
}
