using System.Text.Json;
using System.Text.Json.Serialization;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Pipelines.Vision;

internal sealed partial record VisionConfiguration
{
    public required string ModelType { get; init; }
    public ImageSettings? ImageSettings { get; init; }
    public PatchImageGeometry? PatchImage { get; init; }
    public PatchVideoGeometry? PatchVideo { get; init; }
    public AxialImageGeometry? AxialImage { get; init; }
    public string HiddenAct { get; init; } = "gelu";
    public bool ApplyLayernorm { get; init; } = true;
    public int[] OutIndices { get; init; } = [];
    public int HiddenSize { get; init; } = 768;
    public int? IntermediateSize { get; init; }
    public int NumAttentionHeads { get; init; } = 12;
    public int NumHiddenLayers { get; init; } = 12;
    public int NumRegisterTokens { get; init; }
    public bool InterpolateAntialias { get; init; }
    public int ImageSize { get; init; } = 224;
    public int PatchSize { get; init; } = 16;
    public int NumFrames { get; init; } = 16;
    // Legacy VideoMAE exports store a scalar. ViViT can use [frames, height, width],
    // already resolved in PatchVideo from the actual convolution kernel.
    public JsonElement? TubeletSize { get; init; }
    internal int LegacyTubeletFrames => TubeletSize is { ValueKind: JsonValueKind.Number } size &&
        size.TryGetInt32(out int frames) && frames > 0 ? frames : 2;
    public int FrequencyStride { get; init; } = 10;
    public int TimeStride { get; init; } = 10;
    public int NumMelBins { get; init; } = 128;
    public string? SpectrogramPrefix { get; init; }
    public int MaxLength { get; init; } = 1024;
    public string? ProblemType { get; init; }
    public int MaxPositionEmbeddings { get; init; } = 40;
    public int MaxImageLength { get; init; } = -1;
    public double LayerNormEps { get; init; } = 1e-12;
    public bool UseMeanPooling { get; init; } = true;
    [JsonPropertyName("id2label")] public Dictionary<int, string>? Labels { get; init; }
    public string Label(int index) => Labels?.GetValueOrDefault(index) ?? $"LABEL_{index}";
}
