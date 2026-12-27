using System.Text.Json.Serialization;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Compute.Planning;

public sealed partial record DiffusionLayout
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GuidanceGeometry? Guidance { get; init; }

    public bool SupportsPairedGuidance(string? task) =>
        task is "text-to-video" or "image-to-video" && PathForGuidance(task == "image-to-video") != null;

    private DenoisingStack? PathForGuidance(bool image) =>
        Guidance != null && Denoising is { TextSections: true, Streams: null } path &&
        (!image || path.Encoder != null) ? path : null;

    /// <summary>Both branches must be independent conditioned predictions on the same latent grid.</summary>
    public PipelineGuidance? PairedGuidance(RenderExtent size, int block, int steps, double scale, double automatic)
    {
        if (Guidance == null || PathForGuidance(size.ImageConditioning) is not { } path ||
            block < path.Denoise || block > path.LastDenoise ||
            size.Width % SpatialScale != 0 || size.Height % SpatialScale != 0 || (size.Frames - 1) % TemporalScale != 0)
            return null;
        return Guidance.ForBlock(path.Denoise, path.LastDenoise, block, path.ExpertBoundary, steps,
            LatentChannels, (size.Frames - 1) / TemporalScale + 1, size.Height / SpatialScale, size.Width / SpatialScale,
            size.ImageConditioning, size.TextLength, path.TextWidth, scale, automatic);
    }
}

public sealed record GuidanceGeometry(int TextLimit, bool TemporalFirst, FlowClock? Clock = null,
    double? HighScale = null, double? LowScale = null)
{
    public PipelineGuidance? ForBlock(int denoise, int last, int block, double? boundary, int steps,
        int channels, int frames, int height, int width, bool image, int textLength, int textWidth,
        double scale, double automatic)
    {
        int first = 0, end = steps;
        bool low = block != denoise;
        if (block < denoise || block > last || last - denoise != (boundary.HasValue ? 1 : 0)) return null;
        if (boundary is { } threshold)
        {
            if (Clock == null) return null;
            int cut = Clock.Split(steps, threshold);
            if (low) first = cut;
            else end = cut;
        }
        if (Clock is { NativeFlow: true } && scale == automatic) scale = (low ? LowScale : HighScale) ?? scale;
        if (first >= end || !(scale > 1) || !double.IsFinite(scale)) return null;
        return new(PipelineGuidance.CurrentVersion, block, steps, first, end, channels, frames, height, width,
            TemporalFirst, image, Math.Min(TextLimit, textLength), textWidth, scale);
    }
}
