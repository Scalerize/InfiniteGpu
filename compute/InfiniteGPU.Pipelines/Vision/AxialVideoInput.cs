using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Vision;

/// <summary>Sample complete temporal patches at the processor rate and resolution.</summary>
internal sealed class AxialVideoInput(StageContext stage, AxialTowerGeometry tower)
{
    private sealed record Sampling
    {
        public bool DoSampleFrames { get; init; } = true;
        public double? Fps { get; init; }
    }

    internal void Visit(Action<Tensor, HybridVisionGrid> consume)
    {
        var processor = AxialProcessor.Load(stage.Model);
        var shape = processor.Apply(tower);
        var settings = Configuration.ReadOrDefault<Sampling>(processor.Video);
        var pixels = Configuration.ReadOrDefault<ImageSettings>(processor.Video);
        if (settings.Fps is { } target && (!double.IsFinite(target) || target <= 0) || pixels.DoCenterCrop)
            throw new InvalidDataException("Video processor and temporal patch projection differ.");
        using var source = VideoInput.Open(stage);
        int length = source.FrameCount;
        double fps = source.Fps;
        if (!double.IsFinite(fps) || fps <= 0) throw new InvalidDataException("Missing video clock.");
        int cap = Math.Min(Math.Min(stage.Limits.VideoFramesPerPrompt, stage.Limits.MaxVideoFrames), length);
        if (shape.MaxFrames.HasValue) cap = Math.Min(cap, shape.MaxFrames.Value);
        int samples = settings.DoSampleFrames && settings.Fps is { } rate
            ? (int)Math.Min(cap, length * rate / fps) : cap;
        samples = Math.Min(cap, Math.Max(tower.PatchTemporal, samples / tower.PatchTemporal * tower.PatchTemporal));

        if (stage.Limits.InputGridRows == 0 && shape.MaxFrameTokens > tower.Tokens)
            shape = shape with { MaxFrameTokens = tower.Tokens }; // Legacy reservations used the native grid.
        var (height, width) = shape.ImageSize(source.FrameHeight, source.FrameWidth, stage.Limits.MaxImagePixels,
            stage.Limits.MaxImageSide, video: true);
        int Index(int i) => samples == 1 ? 0 : (int)((long)i * (length - 1) / (samples - 1));
        int Tenths(int first, int _) => checked((int)Math.Round(first * 10d / fps));
        VideoInput.Temporal(stage, source, new ImageProcessor(stage, pixels), samples, tower.PatchTemporal,
            tower.PatchSize, height, width, Index, Tenths, consume);
    }
}
