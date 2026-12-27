using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Media;
using SkiaSharp;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Diffusion;

/// <summary>Encode each RGB frame without retaining an additional full video in managed memory.</summary>
internal static class RenderOutput
{
    internal static PipelineReply Write(StageContext stage, Tensor pixels, RenderSize size, bool video)
    {
        if (!pixels.shape.SequenceEqual([1L, 3, size.Frames, size.Height, size.Width]))
            throw new InvalidDataException("Unexpected VAE output dimensions.");
        long maximum = (long)stage.Limits.MaxOutputMiB << 20;
        if (video)
        {
            string path = Path.Combine(stage.Directory, "render.mp4");
            Mp4Frames.Write(path, size.Width, size.Height, size.Frames, stage.Limits.DiffusionFramesPerSecond,
                maximum, stage.Cancellation, (i, destination) =>
                {
                    using var scope = NewDisposeScope();
                    var bgr = Frame(pixels, i).flip([2]).contiguous();
                    bgr.bytes.CopyTo(destination);
                });
            File.Move(path, stage.OutputPath);
        }
        else
        {
            var rgb = Frame(pixels, 0);
            var alpha = full(new long[] { size.Height, size.Width, 1 }, 255, ScalarType.Byte);
            var rgba = cat([rgb, alpha], 2).contiguous();
            using var bitmap = new SKBitmap(new SKImageInfo(size.Width, size.Height, SKColorType.Rgba8888, SKAlphaType.Opaque));
            rgba.bytes.CopyTo(bitmap.GetPixelSpan());
            using var encoded = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            using var output = File.Create(stage.OutputPath);
            encoded.SaveTo(output);
        }
        long bytes = new FileInfo(stage.OutputPath).Length;
        if (bytes <= 0 || bytes > maximum) throw new InvalidDataException("Invalid rendered file size.");
        return new(Format: video ? "mp4" : "png", InputUnits: 1, OutputUnits: size.Frames);
    }

    private static Tensor Frame(Tensor pixels, int frame)
    {
        var channels = pixels[0].select(1, frame);
        if (!isfinite(channels).all().item<bool>()) throw new InvalidDataException("Non-finite reconstructed pixels.");
        return ((channels.permute(1, 2, 0) + 1) * 127.5).clamp(0, 255).round().to_type(ScalarType.Byte);
    }
}
