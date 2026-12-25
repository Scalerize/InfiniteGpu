using System.Text.Json;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Vision;

/// <summary>Read processor metadata, align spatial axes with the patch grid, and keep only
/// a temporal group of normalized pixels. The final group repeats the last frame if needed.</summary>
internal sealed class HybridVisionInput(StageContext stage, IVisionPatches model, int sampleLimit = int.MaxValue)
{
    private static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    internal void Visit(bool video, Action<Tensor, HybridVisionGrid> consume)
    {
        stage.Cancellation.ThrowIfCancellationRequested();
        var (sampling, settings) = ReadProcessor(video);
        if (settings.DoCenterCrop || settings.DoRescale && !float.IsFinite(settings.RescaleFactor) ||
            settings.DoNormalize && (settings.ImageMean is not { Length: 3 } || settings.ImageStd is not { Length: 3 } ||
                settings.ImageMean.Any(v => !float.IsFinite(v)) || settings.ImageStd.Any(v => !float.IsFinite(v) || v <= 0)))
            throw new InvalidDataException("Invalid image processor.");
        var processor = new ImageProcessor(stage, settings);
        if (video) Clip(processor, sampling, consume);
        else Photo(processor, sampling, consume);
    }

    private (HybridVisionSampling Sampling, ImageSettings Settings) ReadProcessor(bool video)
    {
        string filename = Path.Combine(stage.Model, "processor_config.json");
        if (File.Exists(filename))
        {
            using var stream = File.OpenRead(filename);
            using var json = JsonDocument.Parse(stream);
            if (json.RootElement.TryGetProperty(video ? "video_processor" : "image_processor", out var processor))
                return (HybridVisionSampling.Read(processor, model), processor.Deserialize<ImageSettings>(Options)
                    ?? throw new InvalidDataException("Missing image processing options."));
        }
        return (video ? model.Video : model.Image, Configuration.ReadOrDefault<ImageSettings>(stage.Model,
            video ? "video_preprocessor_config.json" : "preprocessor_config.json"));
    }

    private void Photo(ImageProcessor processor, HybridVisionSampling sampling, Action<Tensor, HybridVisionGrid> consume)
    {
        using var scope = NewDisposeScope();
        using var stream = File.OpenRead(Path.Combine(stage.Directory, "input.image"));
        using var source = processor.Decode(stream);
        var (height, width) = sampling.Resize(source.Height, source.Width, 1, model.Factor, 1,
            stage.Limits.MaxImagePixels, stage.Limits.MaxImageSide);
        CheckGrid(height, width);
        var image = processor.Process(source, width, targetHeight: height);
        consume(image.expand(model.TemporalPatchSize, -1, -1, -1),
            new(height / model.PatchSize, width / model.PatchSize, 0, 1, -1));
    }

    private void CheckGrid(int height, int width)
    {
        if (stage.Limits.InputGridRows > 0 && (long)(height / model.PatchSize) * (width / model.PatchSize) >
            stage.Limits.InputGridRows)
            throw new InvalidDataException("Decoded image exceeds the planned patch grid.");
    }

    private void Clip(ImageProcessor processor, HybridVisionSampling sampling, Action<Tensor, HybridVisionGrid> consume)
    {
        using var scope = NewDisposeScope();
        using var source = VideoInput.Open(stage);
        int length = source.FrameCount;
        int samples = Math.Min(sampleLimit, sampling.Samples(length, source.Fps));
        double fps = Math.Round(source.Fps, 6);
        if (fps <= 0) throw new InvalidDataException("Missing video clock.");
        int temporal = model.TemporalPatchSize;
        var (height, width) = sampling.Resize(source.FrameHeight, source.FrameWidth, samples, model.Factor, temporal,
            stage.Limits.MaxImagePixels, stage.Limits.MaxImageSide);
        CheckGrid(height, width);
        int Index(int i) => samples == 1 ? 0 : (int)Math.Round((double)i * (length - 1) / (samples - 1));
        int Tenths(int first, int last) => checked((int)Math.Round(5d * (first + (long)last) / fps));
        VideoInput.Temporal(stage, source, processor, samples, temporal, model.PatchSize, height, width,
            Index, Tenths, consume);
    }
}
