using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines.Runtime;
using SkiaSharp;

internal static partial class MediaPromptChecks
{
    private const long CodecBytes = 384L << 20;

    // Both the partial-tower witness and complete projections run under the test server's
    // runtime and codec reservations when replayed inside independent AppContainers.
    internal static Func<int, int, PipelineStage> VisualBudget(PipelineLayout layout,
        GatedDecoderGeometry geometry, PipelineRuntimeLimits limits, long binaryBytes, bool video)
    {
        int frames = video ? limits.VideoFramesPerPrompt : 0;
        var workspace = geometry.Workspace(16, binaryBytes, limits.PrefillChunkTokens, limits.InputGridRows,
            frames, limits.SourcePixels);
        layout = geometry.RetainMedia(layout.WithAllocationMargin(15), limits.InputGridRows, frames,
            limits.SourcePixels, CodecBytes);
        return Stages(layout, workspace);
    }

    private static Func<int, int, PipelineStage> VisualBudget(PipelineLayout layout,
        GridPrompt grid, PipelineRuntimeLimits limits, long binaryBytes, bool video)
    {
        var bounds = grid.MaxGrid(video, limits.MaxImagePixels, limits.MaxImageSide,
            Math.Min(limits.MaxVideoFrames, limits.VideoFramesPerPrompt), limits.InputGridRows);
        var workspace = grid.Workspace(bounds, limits.SourcePixels, limits.PrefillChunkTokens, binaryBytes);
        if (video) workspace[0] += CodecBytes;
        return Stages(layout.WithAllocationMargin(15), workspace);
    }

    private static Func<int, int, PipelineStage> Stages(PipelineLayout layout, long[] workspace)
    {
        return (first, count) =>
        {
            var span = layout.Blocks[first..(first + count)];
            long memory = checked((256L << 20) + span.Sum(b => b.Resident) + workspace[first..(first + count)].Max());
            return new(first, count, memory, span.Sum(b => b.Transfer));
        };
    }

    internal static PipelineRuntimeLimits MeasureSource(AxialTowerGeometry tower, PipelineRuntimeLimits limits,
        string input, bool video)
    {
        var (height, width) = Resolution(input, video);
        int cap = Math.Min(limits.MaxVideoFrames, tower.MaxFrames ?? limits.VideoFramesPerPrompt);
        return limits with
        {
            VideoFramesPerPrompt = video ? Math.Min(limits.VideoFramesPerPrompt, cap) : limits.VideoFramesPerPrompt,
            InputGridRows = tower.ImageGridRows(limits.MaxImagePixels, limits.MaxImageSide, height, width, video),
            InputPixels = checked(height * width)
        };
    }

    private static PipelineRuntimeLimits MeasureSource(GridPrompt grid, PipelineRuntimeLimits limits,
        string input, bool video)
    {
        var (height, width) = Resolution(input, video);
        var sampling = video ? grid.Video : grid.Image;
        int pixels = sampling.MaxGroupPixels(height, width, grid.Factor, grid.TemporalPatchSize,
            limits.MaxImagePixels, limits.MaxImageSide, video);
        return limits with { InputGridRows = pixels / grid.PatchSize / grid.PatchSize, InputPixels = checked(height * width) };
    }

    private static (int Height, int Width) Resolution(string input, bool video)
    {
        int height, width;
        if (video)
        {
            using var clip = new OpenCvSharp.VideoCapture(input);
            (height, width) = (clip.FrameHeight, clip.FrameWidth);
        }
        else
        {
            using var codec = SKCodec.Create(input) ?? throw new InvalidDataException("Invalid fixture image.");
            (height, width) = (codec.Info.Height, codec.Info.Width);
        }
        if (height <= 0 || width <= 0) throw new InvalidDataException("Missing fixture resolution.");
        return (height, width);
    }

    private static MediaLayout ProjectionLayout(GatedDecoderGeometry model, int frames, string? activation = null,
        PipelineRuntimeLimits? limits = null)
    {
        limits ??= new();
        int rows = model.VisionConfig!.ImageGridRows(limits.MaxImagePixels, limits.MaxImageSide, video: frames > 0);
        if (frames == 0 && rows > 0 && activation != null)
        {
            using var stream = File.OpenRead(activation);
            ActivationStream.ValidateHeader(stream, model.Embedding, stream.Length);
            if (ActivationStream.ReadInteger(stream) == 1) rows = 0; // Older exports with a fixed raster.
        }
        return MediaLayout.ForGated(model, frames, rows);
    }
}
