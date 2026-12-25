using System.Text.Json;
using System.Text.Json.Serialization;

namespace InfiniteGPU.Compute.Planning;

public readonly record struct ContrastiveTower(int Width, int Expansion, int Heads, int Layers, int Positions)
{
    internal void Validate()
    {
        if (Width < 1 || Expansion < 1 || Heads < 1 || Width % Heads != 0 || Layers < 1 || Positions < 1)
            throw new InvalidDataException("Invalid contrastive encoder dimensions.");
    }
}

public sealed record TemporalIntegration(int Layers, int Heads, int Expansion, int PromptLayers, int PromptHeads,
    int PromptExpansion);

/// <summary>Visual embeddings stop at the projection. Only label classification
/// requires a tokenizer, the text encoder and any video-conditioned prompts.</summary>
public sealed partial record ContrastiveGeometry(ContrastiveTower Vision, ContrastiveTower Text, int ImageSize,
    int PatchSize, int Frames, int Projection, bool Sigmoid, TemporalIntegration? Temporal = null)
{
    internal static readonly JsonSerializerOptions Options = new()
        { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    public bool FeaturesOnly { get; init; }
    [JsonIgnore] public bool Video => Temporal != null;
    [JsonIgnore] public int Bridge => checked(Vision.Layers + 1);
    [JsonIgnore] public int Blocks => checked(Bridge + (FeaturesOnly ? 1 : Text.Layers + 2));
    [JsonIgnore] public string FeatureTask => Video ? "video-feature-extraction" : "image-feature-extraction";
    [JsonIgnore] public string LabelTask => Video ? "zero-shot-video-classification" : "zero-shot-image-classification";

    public void Validate()
    {
        Vision.Validate();
        Text.Validate();
        if (PatchSize <= 0 || ImageSize < PatchSize || ImageSize % PatchSize != 0 ||
            Vision.Positions != checked(ImageSize / PatchSize * (ImageSize / PatchSize) + (Sigmoid ? 0 : 1)) ||
            Projection <= 0 || Frames <= 0 || Temporal == null && Frames != 1 || Sigmoid && Projection != Vision.Width ||
            Temporal is { } t && (Sigmoid || t.Layers <= 0 || t.Expansion <= 0 || t.Heads <= 0 || Projection % t.Heads != 0 ||
                t.PromptLayers <= 0 || t.PromptExpansion <= 0 || t.PromptHeads <= 0 || Projection % t.PromptHeads != 0))
            throw new InvalidDataException("Invalid visual projection or temporal integration dimensions.");
        _ = Blocks;
    }

    internal static PipelineNetwork Read(JsonElement element)
    {
        var geometry = element.Deserialize<ContrastiveGeometry>(Options)
            ?? throw new InvalidDataException("Missing contrastive encoder dimensions.");
        return geometry.Network();
    }

    public PipelineNetwork Network()
    {
        Validate();
        int tokens = checked(Frames * (Vision.Positions + (Video ? 1 : 0)));
        return new(PipelineFamily.DualEncoder, Blocks - 2, Vision.Width, Vision.Expansion,
            Vision.Heads, tokens, VisualLayers: Vision.Layers) { Contrastive = this };
    }
}

public sealed partial record PipelineNetwork
{
    public ContrastiveGeometry? Contrastive { get; init; }

    internal PipelineNetwork VisualFeatures()
    {
        var geometry = Contrastive ?? throw new InvalidOperationException("No visual projection.");
        return this with { Layers = geometry.Vision.Layers, Contrastive = geometry with { FeaturesOnly = true } };
    }
}
