using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

/// <summary>Spatial conditioning combines selected zero-based vision blocks with a learned image projection.</summary>
public sealed record SpatialEncoderConfiguration(
    int Width,
    int Height,
    int PatchSize,
    int HiddenSize,
    int NumHiddenLayers,
    int NumAttentionHeads,
    int NumRegisterTokens,
    int[] LayerIndices,
    bool NormalizeCombined = true,
    double LayerNormEps = 1e-6)
{
    // Optional operation metadata keeps older leases with the original DINOv2 layout readable.
    public string Stack { get; init; } = SpatialGeneration.Backbone + "encoder.layer.";
    public int? TotalLayers { get; init; }
    public ImageProjectionNames Projections { get; init; } = new(ImageFeedForward.Dense, true);
    public LearnedImageGrid? PositionTable { get; init; }
    public string HiddenAct { get; init; } = "gelu";

    public int Tokens => checked(Width / PatchSize * (Height / PatchSize) + NumRegisterTokens + 1);
    public int Blocks => checked(NumHiddenLayers + 1);

    public AxialImageGeometry? Grid(int expansion)
    {
        if (PositionTable == null) return null;
        return new(SpatialGeneration.Backbone, Stack, Height, Width, PatchSize, PatchSize, HiddenSize, expansion,
            NumAttentionHeads, TotalLayers ?? NumHiddenLayers, NumRegisterTokens, 1, Projections.FeedForward,
            true, false, false, false, Array.ConvertAll(LayerIndices, static n => checked(n + 1)),
            Projections.Nested, PositionTable, null);
    }

    public void Validate()
    {
        if (Width <= 0 || Height <= 0 || PatchSize <= 0 || Width % PatchSize != 0 || Height % PatchSize != 0 ||
            HiddenSize <= 0 || NumHiddenLayers <= 0 || NumAttentionHeads <= 0 || HiddenSize % NumAttentionHeads != 0 ||
            string.IsNullOrEmpty(Stack) || !Stack.StartsWith(SpatialGeneration.Backbone, StringComparison.Ordinal) ||
            TotalLayers < NumHiddenLayers || PositionTable is { Rows: <= 0 } or { Columns: <= 0 } ||
            !Enum.IsDefined(Projections.FeedForward) || string.IsNullOrEmpty(HiddenAct) ||
            NumRegisterTokens < 0 || LayerIndices is not { Length: > 0 } || !double.IsFinite(LayerNormEps) || LayerNormEps <= 0)
            throw new InvalidDataException("Invalid spatial image encoder geometry.");
        int previous = -1;
        foreach (int index in LayerIndices)
        {
            if (index <= previous || index >= NumHiddenLayers)
                throw new InvalidDataException("Invalid or unordered image feature indices.");
            previous = index;
        }
        if (PositionTable != null && previous != NumHiddenLayers - 1)
            throw new InvalidDataException("A spatial image stage extends beyond its selected outputs.");
        _ = Tokens;
        _ = Blocks;
    }
}
