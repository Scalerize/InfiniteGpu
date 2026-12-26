using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Vision;

internal sealed record DepthConfiguration(VisionConfiguration BackboneConfig, double[] ReassembleFactors,
    int PatchSize, int HeadInIndex = -1, string DepthEstimationType = "relative", double? MaxDepth = null);

/// <summary>Carry the selected DINO feature maps through stage boundaries and fuse them from coarse to fine.</summary>
internal sealed class DepthEstimator(StageContext stage, DepthConfiguration config)
{
    private readonly ModelWeights _weights = stage.Weights;
    private readonly VisionConfiguration _vision = config.BackboneConfig.AxialImage is { } grid ?
        VisionConfiguration.FromGrid(grid, config.BackboneConfig.LayerNormEps, config.BackboneConfig.HiddenAct)
            with { ApplyLayernorm = grid.Normalize, ImageSize = config.BackboneConfig.ImageSize } : config.BackboneConfig;

    internal PipelineReply Run()
    {
        int blocks = checked(_vision.NumHiddenLayers + 2);
        if (config.PatchSize < 1 || stage.Start < 0 || stage.Start >= blocks || stage.End <= stage.Start ||
            stage.Last != stage.Runs(blocks - 1) || _vision.OutIndices.Length != config.ReassembleFactors.Length)
            throw new InvalidDataException("Invalid depth stage.");
        var encoder = new VisionLevels(stage, _vision, _vision.AxialImage != null && stage.MultiBlockStage);
        Tensor size, state;
        if (stage.First)
        {
            using var scope = NewDisposeScope();
            var options = Configuration.ReadOrDefault<ImageSettings>(stage.Model, "preprocessor_config.json");
            var processor = new ImageProcessor(stage, options with { EnsureMultipleOf = config.PatchSize });
            var pixels = processor.Load(_vision.ImageSize);
            int h = checked((int)pixels.size(2)) / config.PatchSize;
            int w = checked((int)pixels.size(3)) / config.PatchSize;
            size = tensor(new[] { h, w, processor.OriginalHeight, processor.OriginalWidth }).MoveToOuterDisposeScope();
            state = encoder.Embed(pixels).MoveToOuterDisposeScope();
        }
        else
        {
            long pixels = Math.Min(stage.Limits.DepthInputPixels, stage.Limits.MaxImagePixels);
            long rows = checked(1L + _vision.NumRegisterTokens + pixels / config.PatchSize / config.PatchSize);
            if (stage.Section != null)
                return encoder.Section(checked((int)rows), ActivationLimit.Integers(4), metadata => Raster(metadata).Patches);
            (size, state) = encoder.Resume(rows, ActivationLimit.Integers(4));
        }
        var (height, width, outputH, outputW, patches) = Raster(size);
        var features = encoder.Encode(size, state, patches, stage.Last);
        if (features == null) return new(Format: "igpa");
        using var section = encoder.Head();
        var head = section == null ? this : new DepthEstimator(stage with { Weights = section }, config);
        var prediction = head.Reconstruct(features, height, width);
        var restored = nn.functional.interpolate(prediction, [outputH, outputW], mode: InterpolationMode.Bicubic,
            align_corners: false);
        return RasterOutput.Grayscale(stage, restored, outputH, outputW);
    }

    private (int Height, int Width, int OutputHeight, int OutputWidth, int Patches) Raster(Tensor size)
    {
        if (size.dtype != ScalarType.Int32 || !size.shape.AsSpan().SequenceEqual([4L]))
            throw new InvalidDataException("Invalid depth raster metadata.");
        var dimensions = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, int>(size.bytes);
        int height = dimensions[0], width = dimensions[1], outputH = dimensions[2], outputW = dimensions[3];
        int patches = checked(height * width);
        if (height < 1 || width < 1 || outputH < 1 || outputW < 1 ||
            (long)outputH * outputW > stage.Limits.SourcePixels ||
            (long)Math.Max(height, width) * config.PatchSize > stage.Limits.MaxImageSide ||
            checked((long)patches * config.PatchSize * config.PatchSize) > Math.Min(stage.Limits.DepthInputPixels, stage.Limits.MaxImagePixels))
            throw new InvalidDataException("Invalid depth raster dimensions.");
        return (height, width, outputH, outputW, patches);
    }

    private Tensor Reconstruct(List<Tensor> features, int h, int w)
    {
        using var scope = NewDisposeScope();
        var levels = new Tensor[features.Count];
        for (int i = 0; i < levels.Length; ++i)
        {
            stage.Cancellation.ThrowIfCancellationRequested();
            levels[i] = Reassemble(features[i], i, h, w);
            features[i].Dispose();
        }
        int selected = config.HeadInIndex < 0 ? levels.Length + config.HeadInIndex : config.HeadInIndex;
        if ((uint)selected >= levels.Length) throw new InvalidDataException("Unknown depth prediction layer.");
        Tensor? output = null;
        for (int i = 0; i <= selected; ++i)
        {
            stage.Cancellation.ThrowIfCancellationRequested();
            int level = levels.Length - 1 - i;
            var target = level > 0 ? levels[level - 1] : null;
            var next = Fuse(output, levels[level], target, i);
            output?.Dispose();
            levels[level].Dispose();
            output = next;
        }
        var narrow = Conv(output!, "head.conv1", 1);
        output!.Dispose();
        var scaled = Resize(narrow, h * config.PatchSize, w * config.PatchSize);
        narrow.Dispose();
        var depth = DepthMap(scaled);
        scaled.Dispose();
        var positive = config.DepthEstimationType switch
        {
            "relative" => depth.relu(),
            "metric" => depth.sigmoid(),
            _ => throw new NotSupportedException("Unsupported depth activation.")
        };
        return (positive * (config.MaxDepth ?? 1)).MoveToOuterDisposeScope();
    }

    // Apply the 3x3 prediction convolution in strips of whole rows. Real neighbour
    // rows replace interior padding, and only the central rows feed the 1x1 output.
    private Tensor DepthMap(Tensor image)
    {
        using var scope = NewDisposeScope();
        long height = image.size(2), width = image.size(3);
        long extent = DepthGeometry.StripPixels(height * width, width, config.PatchSize, stage.Limits.PrefillChunkTokens);
        if (extent == height * width)
            return Conv(Conv(image, "head.conv2", 1).relu_(), "head.conv3", 0).MoveToOuterDisposeScope();
        long step = Math.Max(1, extent / width - 2);
        var depth = empty(1, 1, height, width, image.dtype, image.device);
        for (long first = 0; first < height; first += step)
        {
            stage.Cancellation.ThrowIfCancellationRequested();
            using var batch = NewDisposeScope();
            long end = Math.Min(first + step, height), begin = Math.Max(first - 1, 0);
            var input = image.narrow(2, begin, Math.Min(end + 1, height) - begin);
            var hidden = Conv(input, "head.conv2", 1).narrow(2, first - begin, end - first).relu_();
            depth.narrow(2, first, end - first).copy_(Conv(hidden, "head.conv3", 0));
        }
        return depth.MoveToOuterDisposeScope();
    }

    private Tensor Reassemble(Tensor input, int i, int h, int w)
    {
        using var scope = NewDisposeScope();
        var x = _vision.ApplyLayernorm ? _weights.Norm(input, "backbone.layernorm", _vision.LayerNormEps) : input;
        x = x.narrow(1, 1 + _vision.NumRegisterTokens, h * w).transpose(1, 2).reshape(1, -1, h, w).contiguous();
        string prefix = $"neck.reassemble_stage.layers.{i}.";
        x = Conv(x, prefix + "projection", 0);
        double factor = config.ReassembleFactors[i];
        if (factor > 1)
        {
            int stride = checked((int)factor);
            x = nn.functional.conv_transpose2d(x, _weights[prefix + "resize.weight"], _weights.Optional(prefix + "resize.bias"),
                [stride, stride]);
        }
        else if (factor < 1) x = Conv(x, prefix + "resize", 1, checked((int)(1 / factor)));
        return Conv(x, $"neck.convs.{i}", 1).MoveToOuterDisposeScope();
    }

    private Tensor Fuse(Tensor? lower, Tensor current, Tensor? target, int index)
    {
        using var scope = NewDisposeScope();
        string prefix = $"neck.fusion_stage.layers.{index}.";
        var combined = lower is null ? current : lower + Residual(current, prefix + "residual_layer1.");
        var features = Residual(combined, prefix + "residual_layer2.");
        long h = target?.size(2) ?? features.size(2) * 2;
        long w = target?.size(3) ?? features.size(3) * 2;
        return Conv(Resize(features, h, w), prefix + "projection", 0).MoveToOuterDisposeScope();
    }

    private Tensor Residual(Tensor x, string prefix)
    {
        using var scope = NewDisposeScope();
        var y = Conv(x.relu(), prefix + "convolution1", 1);
        return (x + Conv(y.relu(), prefix + "convolution2", 1)).MoveToOuterDisposeScope();
    }

    private Tensor Conv(Tensor x, string name, int padding, int stride = 1) =>
        nn.functional.conv2d(x, _weights[name + ".weight"], _weights.Optional(name + ".bias"),
            [stride, stride], [padding, padding]);

    private static Tensor Resize(Tensor x, long height, long width) =>
        nn.functional.interpolate(x, [height, width], mode: InterpolationMode.Bilinear, align_corners: true);
}
