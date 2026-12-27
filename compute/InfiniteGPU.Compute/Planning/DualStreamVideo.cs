namespace InfiniteGPU.Compute.Planning;

/// <summary>A causal language tower, a pooled text tower and a transformer that first
/// processes image and language streams separately and then joins their projections.</summary>
public sealed record DualStreamVideo(int LatentChannels, int Patch, int HeadWidth, int[] Widths, int Residuals,
    int SingleLayers, int Refiners, int KeyValueWidth, int PoolWidth, int PoolLength, int PoolHeads,
    int PoolLayers, int PoolExpansion)
{
    public bool Glyph { get; init; }
    public const int GlyphPrefix = 108;
    public const int GlyphPrompt = 1000;
    public const int GlyphLength = 256;

    internal const string Language = "text_encoder.layers.";
    internal const string Pooled = "text_encoder_2.text_model.";
    public const int TemporalScale = 4;
    public const int SkipLayers = 2;
    public const int TemplateLength = 95;
    public const int MaximumPrompt = 256;

    internal DiffusionLayout Layout(DenoisingStack path) =>
        new(1 << (Widths.Length - 1), TemporalScale, 1, Patch, Patch, LatentChannels, Widths[^1],
            0, path.TextWidth, path.TextHeads, path.Channels, path.Expansion, path.Layers)
            { Denoising = path };

    internal static int TextBlock(string name, DenoisingStack path)
    {
        if (path.DualStream is { Glyph: true } && name.StartsWith("text_encoder_2.", StringComparison.Ordinal))
            return 0;
        if (name == path.Embedding || name.StartsWith(Pooled, StringComparison.Ordinal) &&
            name != Pooled + "embeddings.position_ids") return 0;
        if (!name.StartsWith(Language, StringComparison.Ordinal)) return PipelineNetwork.Unused;
        int layer = PipelineNetwork.Layer(name, Language) ?? throw new InvalidDataException("Invalid language layer.");
        return (uint)layer < (uint)path.TextLayers ? layer + 1 : PipelineNetwork.Unused;
    }
}
