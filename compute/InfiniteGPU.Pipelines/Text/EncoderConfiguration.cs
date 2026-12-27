using System.Text.Json;
using System.Text.Json.Serialization;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Pipelines.Text;

internal sealed record EncoderConfiguration
{
    public required string ModelType { get; init; }
    public int HiddenSize { get; init; } = 768;
    public int? IntermediateSize { get; init; }
    public int? HiddenDim { get; init; }
    public int NumAttentionHeads { get; init; } = 12;
    public int NumHiddenLayers { get; init; } = 12;
    public int? Dim { get; init; }
    [JsonPropertyName("n_heads")] public int? DistilHeads { get; init; }
    [JsonPropertyName("n_layers")] public int? DistilLayers { get; init; }
    public int MaxPositionEmbeddings { get; init; } = 512;
    public string ProjectionHiddenAct { get; init; } = "relu";
    public string HiddenAct { get; init; } = "gelu";
    public string? Activation { get; init; }
    public int PadTokenId { get; init; }
    public int TypeVocabSize { get; init; } = 2;
    public JsonElement? MaskToken { get; init; }
    public JsonElement? MaskTokenId { get; init; }
    public double LayerNormEps { get; init; } = 1e-12;
    public string PositionEmbeddingType { get; init; } = "absolute";
    public string? ProblemType { get; init; }
    public string SentencePooling { get; init; } = "mean";
    public bool PairScore { get; init; }
    [JsonPropertyName("id2label")] public Dictionary<int, string>? Labels { get; init; }
    [JsonPropertyName("label2id")] public Dictionary<string, int>? InverseLabels { get; init; }
    public int Width => Dim ?? HiddenSize;
    public int Expansion => IntermediateSize ?? HiddenDim ?? checked(Width * 4);
    public int Layers => DistilLayers ?? NumHiddenLayers;
    public int Heads => DistilHeads ?? NumAttentionHeads;
    public bool Roberta => TextEncoderGeometry.UsesPaddedPositions(ModelType);
    public int Start => TextEncoderGeometry.FirstPosition(ModelType, PositionEmbeddingType, PadTokenId);
    public string Label(int index) => Labels?.GetValueOrDefault(index) ?? $"LABEL_{index}";
}
