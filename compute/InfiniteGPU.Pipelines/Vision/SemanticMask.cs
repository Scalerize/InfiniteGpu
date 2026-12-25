using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Pipelines.Runtime;
using SkiaSharp;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Vision;

internal sealed class SemanticMask(StageContext stage, PyramidNames names)
{
    private readonly ModelWeights _weights = stage.Weights;

    internal PipelineReply Decode(IReadOnlyList<Tensor> levels, int height, int width)
    {
        using var logits = Fuse(levels);
        return Render(stage, logits, height, width);
    }

    internal static PipelineReply Render(StageContext stage, Tensor logits, int height, int width)
    {
        if (height <= 0 || width <= 0 || (long)height * width > stage.Limits.SourcePixels ||
            logits.ndim != 4 || logits.size(0) != 1 || logits.size(1) < 1)
            throw new InvalidDataException("Invalid semantic output geometry.");
        long classes = logits.size(1);
        bool gray = classes <= 256;
        var info = new SKImageInfo(width, height, gray ? SKColorType.Gray8 : SKColorType.Rgba8888, SKAlphaType.Opaque);
        using var mask = new SKBitmap(info);
        var best = GC.AllocateUninitializedArray<float>(checked(height * width));
        // Bilinear interpolation precedes argmax. Reducing the classes in order preserves the first index on ties.
        for (int label = 0; label < classes; ++label)
        {
            stage.Cancellation.ThrowIfCancellationRequested();
            using var scope = NewDisposeScope();
            var channel = Resize(logits.narrow(1, label, 1), height, width).contiguous();
            var scores = MemoryMarshal.Cast<byte, float>(channel.bytes);
            var pixels = mask.GetPixelSpan();
            for (int y = 0; y < height; ++y)
            {
                var row = pixels.Slice(y * mask.RowBytes, mask.RowBytes);
                int start = y * width;
                for (int x = 0; x < width; ++x)
                {
                    float value = scores[start + x];
                    if (!float.IsFinite(value)) throw new InvalidDataException("Invalid semantic classification.");
                    if (label > 0 && value <= best[start + x]) continue;
                    best[start + x] = value;
                    if (gray) row[x] = classes == 1 ? (byte)(value > 0 ? 1 : 0) : (byte)label;
                    else
                    {
                        row[4 * x] = (byte)(label >> 16);
                        row[4 * x + 1] = (byte)(label >> 8);
                        row[4 * x + 2] = (byte)label;
                        row[4 * x + 3] = 255;
                    }
                }
            }
        }
        return RasterOutput.Save(stage, mask);
    }

    private Tensor Fuse(IReadOnlyList<Tensor> levels)
    {
        using var scope = NewDisposeScope();
        const string norm = "decode_head.batch_norm";
        var weights = _weights["decode_head.linear_fuse.weight"];
        long height = levels[0].size(2), width = levels[0].size(3), channels = weights.size(0);
        var input = empty(1, channels * levels.Count, height, width, device: CPU);
        for (int i = 0; i < levels.Count; ++i)
        {
            using var layer = NewDisposeScope();
            var map = levels[i];
            var projected = _weights.Linear(map.flatten(2).transpose(1, 2), names.Projection(i))
                .transpose(1, 2).reshape(1, channels, map.size(2), map.size(3));
            var output = input.narrow(1, (levels.Count - i - 1) * channels, channels);
            output.copy_(i == 0 ? projected : Resize(projected, height, width));
            map.Dispose();
        }
        var merged = nn.functional.conv2d(input, weights, _weights.Optional("decode_head.linear_fuse.bias"));
        var features = nn.functional.batch_norm(merged, _weights[norm + ".running_mean"], _weights[norm + ".running_var"],
            _weights[norm + ".weight"], _weights[norm + ".bias"], training: false).relu_();
        return nn.functional.conv2d(features, _weights["decode_head.classifier.weight"],
            _weights.Optional("decode_head.classifier.bias")).MoveToOuterDisposeScope();
    }

    private static Tensor Resize(Tensor map, long h, long w) =>
        nn.functional.interpolate(map, [h, w], mode: InterpolationMode.Bilinear, align_corners: false);
}
